using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Logging;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Util;

namespace QuantConnect.Brokerages.Longbridge;

/// Streams US equity trades and top-of-book quotes into LEAN's normal tick and bar consolidators.
public sealed class LongbridgeDataQueueHandler : IDataQueueHandler
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<(string Symbol, string Kind), Channel> _channels = new();
    private IDataAggregator _aggregator;
    private QuoteProcess _feed;
    private Timer _reconnect;
    private DateTime _nextFxPoll;
    private bool _localPaper;
    private bool _disposed;

    private sealed class Channel(SubscriptionDataConfig config)
    {
        public readonly SubscriptionDataConfig Config = config;
        public int Count = 1;
    }

    public bool IsConnected => _feed?.IsAlive == true;

    public void SetJob(LiveNodePacket job)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_reconnect != null) return;
            _localPaper = job.Brokerage == "PaperBrokerage" && Config.Get("longbridge-mode", "paper") == "live";
            _aggregator = Composer.Instance.GetExportedValueByTypeName<IDataAggregator>("AggregationManager");
            Connect();
            // The official SDK restores subscriptions after websocket loss. Restart a failed SDK process as well.
            _reconnect = new Timer(_ => Reconnect(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }
    }

    private void Connect()
    {
        _feed?.Dispose();
        _feed = null;
        var mode = Config.Get("longbridge-mode", "paper");
        // A broker-routed job validates the account even when LEAN starts market data first.
        // A local PaperBrokerage job uses only the quote service and the simulated LEAN portfolio.
        if (!_localPaper)
        {
            using var account = LongbridgeRestClient.FromEnvironment(mode);
            account.VerifyAccount();
        }
        var python = Config.Get("longbridge-python", "python3");
        var pluginDirectory = Path.GetDirectoryName(typeof(LongbridgeDataQueueHandler).Assembly.Location);
        var script = Path.Combine(pluginDirectory, "longbridge_feed.py");
        var feed = new QuoteProcess(python, script, mode, Dispatch);
        try
        {
            feed.Command("connect");
            foreach (var key in _channels.Keys)
                feed.Command("subscribe", key.Symbol, key.Kind);
            _feed = feed;
        }
        catch
        {
            feed.Dispose();
            throw;
        }
    }

    private void Reconnect()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_disposed) return;
            if (!IsConnected) Connect();
            if (DateTime.UtcNow >= _nextFxPoll)
            {
                _nextFxPoll = DateTime.UtcNow.AddMinutes(1);
                foreach (var key in _channels.Keys.Where(k => k.Kind == "fx"))
                    _feed.Command("refresh", key.Symbol, key.Kind);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Longbridge quote maintenance failed: {ex.Message}");
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    internal static bool SupportsCashCurrency(string currency) =>
        currency == "USD" || (!string.IsNullOrEmpty(currency) && SymbolPropertiesDatabase.FromDataFolder()
            .GetSymbolPropertiesList(Market.Oanda, SecurityType.Forex)
            .Any(p => p.Key.Symbol == currency + "USD" || p.Key.Symbol == "USD" + currency));

    private static (string Symbol, string Kind) Key(SubscriptionDataConfig config) =>
        config.Symbol.SecurityType == SecurityType.Forex
            ? (config.Symbol.Value, "fx")
            : (LongbridgeBrokerage.Ticker(config.Symbol), config.TickType == TickType.Trade ? "trade" : "quote");

    public IEnumerator<BaseData> Subscribe(SubscriptionDataConfig config, EventHandler newDataAvailableHandler)
    {
        var equity = config.Symbol.SecurityType == SecurityType.Equity && config.Symbol.ID.Market == Market.USA;
        var cashConversion = config.Symbol.SecurityType == SecurityType.Forex && config.IsInternalFeed &&
            config.Symbol.Value.Length == 6 && config.TickType == TickType.Quote;
        if ((!equity && !cashConversion) ||
            config.Symbol.IsCanonical() || config.Symbol.Value.Contains("-UNIVERSE-", StringComparison.OrdinalIgnoreCase) ||
            (config.Type != typeof(Tick) && config.Type != typeof(TradeBar) && config.Type != typeof(QuoteBar)) ||
            (config.TickType != TickType.Quote && config.TickType != TickType.Trade))
            return null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsConnected) Connect();
            var key = Key(config);
            var enumerator = _aggregator.Add(config, newDataAvailableHandler);
            if (_channels.TryGetValue(key, out var existing))
            {
                existing.Count++;
                return enumerator;
            }
            _channels[key] = new Channel(config);
            try
            {
                _feed.Command("subscribe", key.Symbol, key.Kind);
                return enumerator;
            }
            catch
            {
                _channels.TryRemove(key, out _);
                _aggregator.Remove(config);
                enumerator.Dispose();
                throw;
            }
        }
    }

    public void Unsubscribe(SubscriptionDataConfig config)
    {
        lock (_gate)
        {
            var key = Key(config);
            if (!_channels.TryGetValue(key, out var channel)) return;
            _aggregator.Remove(config);
            if (--channel.Count > 0) return;
            _channels.TryRemove(key, out _);
            if (IsConnected)
            {
                try { _feed.Command("unsubscribe", key.Symbol, key.Kind); }
                catch
                {
                    // Closing this session releases even a remotely accepted but unacknowledged subscription.
                    _feed.Dispose();
                    _feed = null;
                    throw;
                }
            }
        }
    }

    private void Dispatch(JsonElement message)
    {
        var kind = message.GetProperty("kind").GetString();
        var symbol = message.GetProperty("symbol").GetString();
        if (!_channels.TryGetValue((symbol, kind), out var channel)) return;
        var config = channel.Config;
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(message.GetProperty("ms").GetInt64()).UtcDateTime;
        var time = utc.ConvertFromUtc(config.ExchangeTimeZone);
        decimal Price(string key) => decimal.Parse(message.GetProperty(key).GetString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (kind == "fx")
        {
            // Account reference marks have no executable size. LEAN uses the price for cash conversion only.
            var rate = Price("rate");
            if (rate > 0) _aggregator.Update(new Tick(time, config.Symbol, rate, rate));
            return;
        }
        var tick = kind == "trade"
            ? new Tick(time, config.Symbol, message.GetProperty("condition").GetString(), "",
                message.GetProperty("size").GetInt64(), Price("price"))
            : new Tick(time, config.Symbol, message.GetProperty("bidSize").GetInt64(), Price("bid"),
                message.GetProperty("askSize").GetInt64(), Price("ask"));
        if (tick.IsValid()) _aggregator.Update(tick);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _reconnect?.Dispose();
            _feed?.Dispose();
            _feed = null;
            _channels.Clear();
        }
    }

    /// The caller serializes commands. Read ticks continuously, including while a subscription is awaiting acknowledgement.
    private sealed class QuoteProcess : IDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _pending = new();
        private int _nextId;
        private volatile bool _ended;

        public bool IsAlive => !_ended;

        public QuoteProcess(string python, string script, string mode, Action<JsonElement> dispatch)
        {
            var info = new ProcessStartInfo(python) {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            info.ArgumentList.Add("-I");
            info.ArgumentList.Add(script);
            info.ArgumentList.Add(mode);
            // The SDK exposes local-wall-time datetimes. Pin the bridge to UTC for DST-safe conversion.
            info.Environment["TZ"] = "UTC";
            _process = Process.Start(info) ?? throw new IOException("Unable to start Longbridge quote SDK");
            _ = ReadOutput(dispatch);
        }

        public void Command(string action, string symbol = "", string kind = "")
        {
            var id = ++_nextId;
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = reply;
            try
            {
                if (_ended) throw new IOException("Longbridge quote SDK stopped");
                _process.StandardInput.WriteLine(JsonSerializer.Serialize(new { id, action, symbol, kind }));
                _process.StandardInput.Flush();
                var error = reply.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                if (error != null) throw new InvalidOperationException($"Longbridge {action}: {error}");
            }
            catch (TimeoutException)
            {
                // A late subscription acknowledgement is ambiguous. Start from known subscriptions on reconnect.
                if (!_process.HasExited) _process.Kill();
                _ended = true;
                throw;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        private async Task ReadOutput(Action<JsonElement> dispatch)
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is string line)
                {
                    using var document = JsonDocument.Parse(line);
                    var msg = document.RootElement;
                    if (msg.TryGetProperty("id", out var id))
                    {
                        if (_pending.TryGetValue(id.GetInt32(), out var reply))
                            reply.TrySetResult(msg.TryGetProperty("error", out var error) ? error.GetString() : null);
                    }
                    else dispatch(msg);
                }
            }
            catch (Exception ex)
            {
                if (!_ended) Log.Error($"Longbridge quote stream failed: {ex.Message}");
            }
            finally
            {
                _ended = true;
                foreach (var waiter in _pending.Values)
                    waiter.TrySetException(new EndOfStreamException("Longbridge quote SDK stopped"));
            }
        }

        public void Dispose()
        {
            _ended = true;
            try
            {
                try { _process.StandardInput.Close(); }
                catch (IOException) { /* The SDK process already closed the pipe. */ }
                if (!_process.WaitForExit(1500)) _process.Kill();
            }
            finally
            {
                _process.Dispose();
            }
        }
    }
}
