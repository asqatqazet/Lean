using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuantConnect.Brokerages;
using QuantConnect.Configuration;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.TimeInForces;
using QuantConnect.Packets;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Longbridge;

public sealed class LongbridgeBrokerageFactory() : BrokerageFactory(typeof(LongbridgeBrokerage))
{
    public override Dictionary<string, string> BrokerageData => new() { ["longbridge-mode"] = Config.Get("longbridge-mode") };
    public override IBrokerageModel GetBrokerageModel(IOrderProvider orders) => new DefaultBrokerageModel();
    public override IBrokerage CreateBrokerage(LiveNodePacket job, IAlgorithm algorithm) =>
        new LongbridgeBrokerage(LongbridgeRestClient.FromEnvironment(job.BrokerageData["longbridge-mode"]));
    public override void Dispose() { }
}

[BrokerageFactory(typeof(LongbridgeBrokerageFactory))]
public sealed class LongbridgeBrokerage : Brokerage
{
    internal const string OrderPath = "/v1/trade/order";
    private const string OpenStatuses =
        "status=NotReported&status=ReplacedNotReported&status=ProtectedNotReported&status=VarietiesNotReported&status=DelayedNotReported" +
        "&status=WaitToNew&status=NewStatus&status=WaitToReplace&status=PendingReplaceStatus&status=ReplacedStatus" +
        "&status=PartialFilledStatus&status=WaitToCancel&status=PendingCancelStatus";
    private static readonly Regex EquityTicker = new(@"^[A-Z][A-Z0-9]*(?:[.-][A-Z0-9]+)*$", RegexOptions.CultureInvariant);
    private static readonly Regex OptionTicker = new(@"[0-9]{6}[CP][0-9]{3,}$", RegexOptions.CultureInvariant);

    private sealed class Tracked(Order order, int sign, decimal initialFill)
    {
        internal Order Order { get; } = order;
        internal int Sign { get; } = sign;
        internal decimal InitialFill { get; } = initialFill;
        internal decimal Filled { get; set; } = initialFill;
        internal decimal Notional { get; set; }
        internal decimal Fees { get; set; }
        internal decimal AcceptedQuantity { get; set; } = order.Quantity;
        internal OrderStatus ReportedStatus { get; set; } = OrderStatus.Submitted;
        internal decimal? AcceptedPrice { get; set; } = (order as LimitOrder)?.LimitPrice;
    }

    private readonly LongbridgeRestClient _api;
    private readonly object _gate = new();
    private readonly Dictionary<string, Tracked> _orders = new();
    private readonly Timer _timer;
    private volatile bool _active, _healthy, _uncertainSubmission;
    private int _polling;
    private DateTime _lastCheck;
    public override bool IsConnected => _active && _healthy;

    internal LongbridgeBrokerage(LongbridgeRestClient api) : base("Longbridge")
    {
        _api = api;
        _timer = new Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public override void Connect()
    {
        lock (_gate)
        {
            if (IsConnected) return;
            _api.VerifyAccount();
            _lastCheck = DateTime.UtcNow;
            _active = _healthy = true;
            _timer.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    public override void Disconnect()
    {
        lock (_gate)
        {
            _active = _healthy = false;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public override void Dispose()
    {
        Disconnect();
        _timer.Dispose();
        _api.Dispose();
    }

    internal static string Ticker(Symbol symbol)
    {
        if (symbol.SecurityType != SecurityType.Equity || symbol.ID.Market != Market.USA ||
            !EquityTicker.IsMatch(symbol.Value) || OptionTicker.IsMatch(symbol.Value))
            throw new NotSupportedException($"Longbridge adapter requires a US stock or ETF. Received {symbol}.");
        return symbol.Value + ".US";
    }

    private static Symbol ParseSymbol(string brokerTicker)
    {
        if (brokerTicker == null || !brokerTicker.EndsWith(".US", StringComparison.Ordinal))
            throw new NotSupportedException($"Unsupported Longbridge holding or order: {brokerTicker}.");
        var symbol = Symbol.Create(brokerTicker[..^3], SecurityType.Equity, Market.USA);
        Ticker(symbol);
        return symbol;
    }

    public override List<CashAmount> GetCashBalance()
    {
        var balances = new List<CashAmount>();
        if (_api.IsUs)
        {
            foreach (var cash in _api.Get("/v1/us/assets/overview").Rows("cash_list"))
                balances.Add(new(cash.Number("total_amount"), cash.Text("currency")));
        }
        else
        {
            foreach (var account in _api.Get("/v1/asset/account").Rows("list"))
            {
                var currencies = account.Rows("cash_infos").ToList();
                if (currencies.Count == 0)
                    balances.Add(new(account.Number("total_cash"), account.Text("currency")));
                foreach (var row in currencies)
                    balances.Add(new(row.Number("available_cash") + row.Number("frozen_cash"), row.Text("currency")));
            }
        }
        var totals = balances.GroupBy(c => c.Currency)
            .Select(g => new CashAmount(g.Sum(c => c.Amount), g.Key)).Where(c => c.Amount != 0).ToList();
        foreach (var balance in totals)
            if (!LongbridgeDataQueueHandler.SupportsCashCurrency(balance.Currency))
                throw new NotSupportedException($"Cannot value this account's nonzero {balance.Currency} cash balance in LEAN.");
        return totals;
    }

    public override List<Holding> GetAccountHoldings()
    {
        var holdings = new List<Holding>();
        if (_api.IsUs)
        {
            var overview = _api.Get("/v1/us/assets/overview");
            foreach (var field in new[] { "option_list", "crypto_list", "multi_leg" })
                if (overview.TryGetProperty(field, out var other) && (other.ValueKind == JsonValueKind.Array && other.GetArrayLength() > 0 ||
                    other.ValueKind == JsonValueKind.Object && other.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0)))
                    throw new NotSupportedException("The US equity adapter cannot synchronize " + field + " holdings.");
            foreach (var row in overview.Rows("stock_list"))
            {
                var qty = row.Number("quantity");
                if (qty == 0) continue;
                if (string.Equals(row.Text("position_side"), "SHORT", StringComparison.OrdinalIgnoreCase)) qty = -Math.Abs(qty);
                holdings.Add(new Holding { Symbol = ParseSymbol(row.Text("full_symbol") ?? row.Text("symbol") + ".US"),
                    Quantity = qty, AveragePrice = row.Number("average_cost"), MarketPrice = row.NumberOrZero("last_done"), CurrencySymbol = "$" });
            }
        }
        else
        {
            var funds = _api.Get("/v1/asset/fund").Rows("list").SelectMany(channel => channel.Rows("fund_info"));
            if (funds.Any(fund => fund.NumberOrZero("holding_units") != 0))
                throw new NotSupportedException("The equity adapter cannot synchronize fund holdings.");
            var channels = _api.Get("/v1/asset/stock");
            foreach (var row in channels.Rows("list").SelectMany(c => c.Rows("stock_info")))
            {
                var qty = row.Number("quantity");
                if (qty != 0) holdings.Add(new Holding { Symbol = ParseSymbol(row.Text("symbol")),
                    Quantity = qty, AveragePrice = row.Number("cost_price"), CurrencySymbol = "$" });
            }
        }
        return holdings.GroupBy(h => h.Symbol).Select(group =>
        {
            var holding = group.First();
            if (group.Count() == 1) return holding;
            if (group.Any(h => Math.Sign(h.Quantity) != Math.Sign(holding.Quantity)))
                throw new NotSupportedException($"Cannot merge opposing subaccount positions for {holding.Symbol}");
            var total = group.Sum(h => h.Quantity);
            holding.AveragePrice = group.Sum(h => h.AveragePrice * h.Quantity) / total;
            holding.Quantity = total;
            return holding;
        }).ToList();
    }

    public override List<Order> GetOpenOrders()
    {
        lock (_gate)
        {
            // Include GTC orders from before the API's default 90-day window. Longbridge launched in 2019.
            const long earliest = 1546300800;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var candidates = new Dictionary<string, JsonElement>();
            try { ReadOpenHistory(earliest, now, candidates); }
            catch (Exception ex) when (ex is LongbridgeRejection ||
                ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest })
            {
                // Older gateways accept only one 90-day window per history query.
                const long span = 90 * 86400;
                for (long end = now; end >= earliest; end -= span)
                    ReadOpenHistory(Math.Max(earliest, end - span + 1), end, candidates);
            }
            foreach (var row in _api.Get(OrderPath + "/today", OpenStatuses).Rows("orders"))
                candidates[row.GetProperty("order_id").GetString()] = row;
            var orders = new List<Order>();
            foreach (var (id, row) in candidates)
            {
                if (_orders.TryGetValue(id, out var existing)) { orders.Add(existing.Order); continue; }
                var detail = Detail(id);
                var state = State(detail.Text("status"));
                if (state.IsClosed()) continue;
                var sign = detail.Text(_api.IsUs ? "action" : "side") switch {
                    "Buy" or "1" => 1, "Sell" or "2" => -1, _ => throw new InvalidDataException("Unknown order side.") };
                var filled = Executed(detail);
                var quantity = sign * (detail.Number("quantity") - filled);
                if (quantity == 0) continue;
                var symbol = ParseSymbol(detail.Text("symbol") ?? row.Text("symbol"));
                var time = DateTimeOffset.FromUnixTimeSeconds((long)detail.Number("submitted_at")).UtcDateTime;
                var props = new OrderProperties { TimeInForce = detail.Text("time_in_force") switch {
                    "GTC" or "3" => TimeInForce.GoodTilCanceled, "Day" or "1" => TimeInForce.Day,
                    _ => throw new NotSupportedException("Open order has an unsupported duration.") } };
                Order order = detail.Text("order_type") switch {
                    "LO" => new LimitOrder(symbol, quantity, detail.Number("price"), time, properties: props),
                    "MO" => new MarketOrder(symbol, quantity, time, properties: props),
                    _ => throw new NotSupportedException("Open order has an unsupported Longbridge order type.") };
                order.BrokerId.Add(id);
                order.Status = state;
                _orders[id] = new(order, sign, filled) { Notional = Notional(detail, filled), Fees = Fee(detail)?.Amount ?? 0, ReportedStatus = state };
                orders.Add(order);
            }
            return orders;
        }
    }

    private void ReadOpenHistory(long start, long end, Dictionary<string, JsonElement> orders)
    {
        var filters = OpenStatuses + "&start_at=" + start + "&end_at=" + end;
        var history = _api.Get(OrderPath + "/history", filters);
        if (history.TryGetProperty("has_more", out var more) && more.GetBoolean())
        {
            // Some gateways cap results at 1,000 and do not implement a page cursor.
            if (start == end) throw new InvalidDataException("Open-order history exceeded Longbridge's limit within one second.");
            long middle = start + (end - start) / 2;
            ReadOpenHistory(start, middle, orders);
            ReadOpenHistory(middle + 1, end, orders);
            return;
        }
        foreach (var row in history.Rows("orders"))
            orders[row.GetProperty("order_id").GetString()] = row;
    }

    public override bool PlaceOrder(Order order)
    {
        lock (_gate)
        {
            if (!IsConnected || _uncertainSubmission) return false;
            if (order.BrokerId.Count > 0) return _orders.ContainsKey(order.BrokerId[0]);
            var symbol = Ticker(order.Symbol);
            if (order.Quantity == 0 || order.GroupOrderManager != null || order.Contingency != null ||
                order.Properties is OrderProperties { Exchange: not null } ||
                order.Type is not (OrderType.Limit or OrderType.Market))
                throw new NotSupportedException("Expected a single market or limit order with non-zero quantity and default routing.");
            var tif = order.TimeInForce switch { DayTimeInForce => "Day", GoodTilCanceledTimeInForce => "GTC",
                _ => throw new NotSupportedException("Longbridge adapter supports Day and GTC orders.") };
            var key = Guid.NewGuid().ToString();
            var body = new Dictionary<string, string> {
                ["symbol"] = symbol, ["order_type"] = order.Type == OrderType.Market ? "MO" : "LO",
                ["side"] = order.Quantity > 0 ? "Buy" : "Sell", ["submitted_quantity"] = Format(Math.Abs(order.Quantity)),
                ["time_in_force"] = tif, ["outside_rth"] = "RTH_ONLY", ["client_request_id"] = key, ["remark"] = "LEAN " + key };
            if (order is LimitOrder limit)
            {
                if (limit.LimitPrice <= 0) throw new ArgumentOutOfRangeException(nameof(limit.LimitPrice));
                body["submitted_price"] = Format(limit.LimitPrice);
            }
            string id;
            try { id = Submit(body); }
            catch (Exception first) when (Ambiguous(first))
            {
                // Both attempts carry exactly the same server-side idempotency key.
                try { id = Submit(body); }
                catch (Exception)
                {
                    _uncertainSubmission = true;
                    OnMessage(new(BrokerageMessageType.Error, "UnconfirmedSubmit",
                        $"Confirm order LEAN {key} in Longbridge before restarting. Submission outcome unknown; new submissions stopped."));
                    throw;
                }
            }
            order.BrokerId.Add(id);
            _orders.Add(id, new(order, Math.Sign(order.Quantity), 0));
            OnOrderEvent(new OrderEvent(order, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.Submitted });
            return true;
        }
    }

    private string Submit(Dictionary<string, string> body) =>
        _api.Send(HttpMethod.Post, OrderPath, payload: body).Text("order_id") is { Length: > 0 } id
            ? id : throw new InvalidDataException("Longbridge did not return an order ID.");
    private static bool Ambiguous(Exception e) => e is TimeoutException or TaskCanceledException or JsonException or InvalidDataException or IOException ||
        e is HttpRequestException h && (h.StatusCode == null || (int)h.StatusCode >= 500 || (int)h.StatusCode == 408);
    private static string Format(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    public override bool UpdateOrder(Order order)
    {
        lock (_gate)
        {
            if (!IsConnected || order is not LimitOrder limit || limit.LimitPrice <= 0 ||
                order.BrokerId.FirstOrDefault() is not string id || !_orders.TryGetValue(id, out var tracked) ||
                Math.Sign(order.Quantity) != tracked.Sign) return false;
            var qty = Math.Abs(order.Quantity) + tracked.InitialFill;
            if (qty <= tracked.Filled) return false;
            try
            {
                _api.Send(HttpMethod.Put, OrderPath, payload: new { order_id = id, quantity = Format(qty), price = Format(limit.LimitPrice) });
            }
            catch
            {
                // LEAN applies the requested change to the object before calling the brokerage.
                order.ApplyUpdateOrderRequest(new(DateTime.UtcNow, order.Id,
                    new() { Quantity = tracked.AcceptedQuantity, LimitPrice = tracked.AcceptedPrice }));
                throw;
            }
            tracked.ReportedStatus = OrderStatus.UpdateSubmitted;
            OnOrderEvent(new OrderEvent(order, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.UpdateSubmitted });
            return true;
        }
    }

    public override bool CancelOrder(Order order)
    {
        lock (_gate)
        {
            if (!IsConnected || order.BrokerId.FirstOrDefault() is not string id || !_orders.ContainsKey(id)) return false;
            _api.Send(HttpMethod.Delete, OrderPath, IdQuery(id));
            _orders[id].ReportedStatus = OrderStatus.CancelPending;
            // LEAN already emitted CancelPending. A cancel race is settled by reading the broker's final status.
            return true;
        }
    }

    private static string IdQuery(string id) => "order_id=" + Uri.EscapeDataString(id);
    private JsonElement Detail(string id) => _api.IsUs
        ? _api.Get("/v1/us/orders/" + Uri.EscapeDataString(id)).GetProperty("order")
        : _api.Get(OrderPath, IdQuery(id));
    private decimal Executed(JsonElement detail) => detail.Number(_api.IsUs ? "executed_qty" : "executed_quantity");
    private static decimal Notional(JsonElement detail, decimal filled) =>
        detail.NumberOrZero("executed_amount") is > 0 and var total ? total : filled * detail.NumberOrZero("executed_price");
    private static CashAmount? Fee(JsonElement detail)
    {
        if (detail.TryGetProperty("charge_detail", out var fee) && fee.ValueKind == JsonValueKind.Object)
            return new(fee.NumberOrZero("total_amount"), fee.Text("currency") is { Length: > 0 } c ? c : "USD");
        return null;
    }

    private static OrderStatus State(string status) => status switch {
        "FilledStatus" => OrderStatus.Filled, "PartialFilledStatus" => OrderStatus.PartiallyFilled,
        "ExpiredStatus" or "CanceledStatus" or "PartialWithdrawal" => OrderStatus.Canceled,
        "RejectedStatus" => OrderStatus.Invalid, "WaitToCancel" or "PendingCancelStatus" => OrderStatus.CancelPending,
        "WaitToReplace" or "PendingReplaceStatus" or "ReplacedNotReported" => OrderStatus.UpdateSubmitted,
        "ReplacedStatus" or "NewStatus" or "WaitToNew" or "NotReported" or "ProtectedNotReported"
            or "VarietiesNotReported" or "DelayedNotReported" => OrderStatus.Submitted,
        _ => throw new InvalidDataException("Unknown Longbridge order status: " + status) };

    internal void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            string[] ids;
            lock (_gate)
            {
                if (!_active) return;
                if (!_healthy || DateTime.UtcNow - _lastCheck > TimeSpan.FromMinutes(1))
                {
                    _api.VerifyAccount();
                    _lastCheck = DateTime.UtcNow;
                }
                ids = _orders.Keys.ToArray();
            }
            Exception firstFailure = null;
            foreach (var id in ids)
                lock (_gate)
                {
                    if (!_active) return;
                    if (_orders.TryGetValue(id, out var tracked) && tracked.Order.Id > 0)
                    {
                        try { Report(id, tracked, Detail(id)); }
                        catch (Exception ex) { firstFailure ??= ex; }
                    }
                }
            if (firstFailure != null) throw firstFailure;
            if (_active && !_healthy)
            {
                _healthy = true;
                OnMessage(BrokerageMessageEvent.Reconnected("Longbridge order reconciliation resumed."));
            }
        }
        catch (Exception ex)
        {
            if (_active && _healthy)
            {
                _healthy = false;
                OnMessage(BrokerageMessageEvent.Disconnected("Longbridge order poll failed: " + ex.Message));
            }
        }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private void Report(string id, Tracked tracked, JsonElement detail)
    {
        var state = State(detail.Text("status"));
        var total = Executed(detail);
        // Detail responses are cumulative; ignore stale snapshots and deliver each fill only once.
        if (total < tracked.Filled) return;
        var delta = total - tracked.Filled;
        var observed = DateTime.UtcNow;
        foreach (var key in new[] { "updated_at", "done_at" })
            if (long.TryParse(detail.Text(key), out var seconds) && seconds > 0)
            {
                observed = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
                break;
            }
        var notional = Notional(detail, total);
        if (state == OrderStatus.Filled && total == 0) throw new InvalidDataException("Filled order has no executed quantity.");
        if (state is OrderStatus.Submitted or OrderStatus.PartiallyFilled)
        {
            var quantity = tracked.Sign * (detail.Number("quantity") - tracked.InitialFill);
            var price = tracked.Order is LimitOrder ? detail.Number("price") : (decimal?)null;
            if (quantity != tracked.Order.Quantity || price != (tracked.Order as LimitOrder)?.LimitPrice)
            {
                // The gateway's confirmed terms are authoritative after an asynchronous replace/reject.
                tracked.Order.ApplyUpdateOrderRequest(new(DateTime.UtcNow, tracked.Order.Id,
                    new() { Quantity = quantity, LimitPrice = price }));
                OnOrderUpdated(new() { OrderId = tracked.Order.Id, Quantity = quantity });
            }
            tracked.AcceptedQuantity = quantity;
            tracked.AcceptedPrice = price;
        }
        if (delta > 0)
        {
            var price = (notional - tracked.Notional) / delta;
            if (price <= 0) throw new InvalidDataException("Longbridge has not provided the fill price.");
            var fees = Fee(detail);
            var orderFee = fees.HasValue ? new OrderFee(new CashAmount(fees.Value.Amount - tracked.Fees, fees.Value.Currency)) : OrderFee.Zero;
            var fill = new OrderEvent(tracked.Order, observed, orderFee) {
                Status = state == OrderStatus.Filled ? OrderStatus.Filled : OrderStatus.PartiallyFilled,
                FillPriceCurrency = "USD", FillPrice = price, FillQuantity = tracked.Sign * delta };
            tracked.Filled = total;
            tracked.Notional = notional;
            tracked.Fees = fees?.Amount ?? tracked.Fees;
            tracked.ReportedStatus = fill.Status;
            OnOrderEvent(fill);
        }
        if (!state.IsClosed() && tracked.ReportedStatus != state)
        {
            OnOrderEvent(new OrderEvent(tracked.Order, observed, OrderFee.Zero) { Status = state });
            tracked.ReportedStatus = state;
        }
        if (state.IsClosed())
        {
            _orders.Remove(id);
            if (state != OrderStatus.Filled || delta == 0)
                OnOrderEvent(new OrderEvent(tracked.Order, observed, OrderFee.Zero, detail.Text("msg") ?? "") { Status = state });
        }
    }
}
