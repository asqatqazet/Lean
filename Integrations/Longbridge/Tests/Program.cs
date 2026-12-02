using System.Net;
using System.Text;
using System.Text.Json;
using QuantConnect;
using QuantConnect.Brokerages.Longbridge;
using QuantConnect.Orders;
using QuantConnect.Data.Auxiliary;
using QuantConnect.Interfaces;
using QuantConnect.Util;

// The injected HTTP handler responds in memory. All credentials here are synthetic.
static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
}
static void MustFail(Action call)
{
    try { call(); } catch { return; }
    throw new Exception("Expected a failure");
}
static Order Ticket(int id, decimal quantity)
{
    var order = new LimitOrder(Symbol.Create("SPY", SecurityType.Equity, Market.USA), quantity, 101m, DateTime.UtcNow);
    typeof(Order).GetProperty("Id")!.SetValue(order, id);
    return order;
}
Composer.Instance.AddPart<IMapFileProvider>(new EmptyMaps());
var signature = LongbridgeRestClient.Signature("POST", "/v1/trade/order", "", "key", "secret", "token", "1700000000", "{}");
Check(signature.EndsWith("29f66370e71af870a1544d50d73f89f1542cc26e781ca6e46ecfd91e6fa1badb"), "HMAC vector");
static string Token(string channel) => "hk_x." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ac=channel }))).TrimEnd('=').Replace('+','-').Replace('/','_') + ".s";
MustFail(() => new LongbridgeRestClient("paper", "key", "secret", Token("lb"), new FakeGateway()));
MustFail(() => new LongbridgeRestClient("live", "key", "secret", Token("lb_papertrading"), new FakeGateway()));
var wrong = new FakeGateway { Channel = "lb" };
using (var client = new LongbridgeRestClient("paper", "key", "secret", "token", wrong))
{
    MustFail(client.VerifyAccount);
    MustFail(() => client.Send(HttpMethod.Post, "/v1/trade/order"));
    Check(wrong.Writes.Count == 0, "Paper/live channel guard");
}
MustFail(() => new LongbridgeRestClient("paper", "us_key", "secret", "token", new FakeGateway()));
var gateway = new FakeGateway();
using (var broker = new LongbridgeBrokerage(new("paper", "key", "secret", "token", gateway)))
{
    broker.Connect();
    Check(gateway.Paper && gateway.Region == "ap", "AP paper route");
    Check(broker.GetCashBalance().Single().Amount == 301, "Currency cash balance");
    Check(broker.GetAccountHoldings().Single().Quantity == 2, "US equity holdings");
    var order = Ticket(1, -3);
    var events = new List<OrderEvent>();
    broker.OrdersStatusChanged += (_, items) => events.AddRange(items);
    gateway.DropFirstSubmission = true;
    Check(broker.PlaceOrder(order), "Submit limit sell");
    var posts = gateway.Writes.Where(r => r.Method == "POST").ToList();
    Check(posts.Count == 2 && posts[0].Body == posts[1].Body, "Retries reuse identical idempotency key and payload");
    using var body = JsonDocument.Parse(posts[0].Body);
    Check(body.RootElement.GetProperty("side").GetString() == "Sell" && body.RootElement.GetProperty("submitted_quantity").GetString() == "3", "Signed quantity routing");
    Check(broker.UpdateOrder(order), "Update working limit");
    Check(broker.CancelOrder(order), "Cancel request");
    gateway.Status = "PartialFilledStatus"; gateway.Filled = 1; gateway.Avg = 100;
    broker.Poll(); broker.Poll();
    gateway.Status = "PartialWithdrawal"; gateway.Filled = 2; gateway.Avg = 105;
    broker.Poll(); broker.Poll();
    var fills = events.Where(x => x.FillQuantity != 0).ToArray();
    Check(fills.Length == 2 && fills[0].FillQuantity == -1 && fills[0].FillPrice == 100 &&
        fills[1].FillQuantity == -1 && fills[1].FillPrice == 110 && events.Last().Status == OrderStatus.Canceled,
        "Partial fills, cumulative VWAP, duplicate polling, cancel race");
    gateway.Status = "PartialFilledStatus"; gateway.Filled = 1; gateway.Avg = 100; gateway.IncludeOpen = true;
    var restored = broker.GetOpenOrders().Single();
    Check(restored.Quantity == -2 && restored.BrokerId.Single() == "77", "Restore remaining quantity for partially filled GTC");
    typeof(Order).GetProperty("Id")!.SetValue(restored, 20);
    gateway.Status = "FilledStatus"; gateway.Filled = 3; gateway.Avg = 110;
    broker.Poll(); broker.Poll();
    Check(events.Last().Status == OrderStatus.Filled && events.Last().FillPrice == 115 &&
        events.Last().FillQuantity == -2, "Restart baseline, final fill and no duplicate historical fills");
}
var us = new FakeGateway();
using (var broker = new LongbridgeBrokerage(new("live", "us_key", "us_secret", "us_token", us)))
{
    broker.Connect();
    Check(!us.Paper && us.Region == "us", "Real US routing");
    Check(broker.GetCashBalance().Single().Amount == 400 && broker.GetAccountHoldings().Single().AveragePrice == 100,
        "US account assets and holdings");
}
var uncertain = new FakeGateway { LoseAllSubmissions = true };
using (var broker = new LongbridgeBrokerage(new("paper", "key", "secret", "token", uncertain)))
{
    broker.Connect();
    MustFail(() => broker.PlaceOrder(Ticket(1, 1)));
    Check(!broker.PlaceOrder(Ticket(2, 1)) && uncertain.Writes.Count == 2, "Unknown submission must prevent repeat orders");
}
Console.WriteLine("Passed offline Longbridge signing, routing, account guards, balances, holdings, order lifecycle and recovery.");

sealed class FakeGateway : HttpMessageHandler
{
    internal string Channel = "lb_papertrading", Status = "NewStatus", Region = "";
    internal bool Paper, DropFirstSubmission, LoseAllSubmissions, IncludeOpen;
    internal decimal Filled, Avg;
    internal List<(string Method, string Body)> Writes = new();
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token) =>
        Task.FromResult(Send(req, token));
    protected override HttpResponseMessage Send(HttpRequestMessage req, CancellationToken token)
    {
        if (req.RequestUri.Host != "openapi.longbridge.com") throw new Exception("Unexpected host");
        Paper = req.Headers.Contains("X-Papertrading");
        Region = req.Headers.GetValues("X-Dc-Region").Single();
        if (!req.Headers.Contains("X-Api-Signature")) throw new Exception("Unsigned request");
        var path = req.RequestUri.AbsolutePath;
        object data;
        if (req.Method != HttpMethod.Get)
        {
            Writes.Add((req.Method.Method, req.Content?.ReadAsStringAsync(token).GetAwaiter().GetResult() ?? ""));
            if (req.Method == HttpMethod.Post && (LoseAllSubmissions || DropFirstSubmission && Writes.Count == 1))
                throw new HttpRequestException("Synthetic lost acknowledgment");
            data = req.Method == HttpMethod.Post ? new { order_id = "77" } : new { };
        }
        else data = path switch {
            "/v1/asset/fund" => new { list = Array.Empty<object>() },
            "/v1/asset/stock" => new { list = new[] { new { account_channel = Channel, stock_info = new[] { new { symbol = "SPY.US", quantity = "2", cost_price = "100" } } } } },
            "/v1/asset/account" => new { list = new[] { new { cash_infos = new[] { new { currency = "USD", available_cash = "300", frozen_cash = "1" } } } } },
            "/v1/us/assets/overview" => new { currency = "USD", cash_list = new[] {new { currency = "USD", total_amount = "400" }}, stock_list = new[] {new {full_symbol = "SPY.US", quantity = "2", average_cost = "100", last_done = "101" }} },
            "/v1/trade/order/history" or "/v1/trade/order/today" => new { orders = IncludeOpen ? new[] { new { order_id = "77" }} : [], has_more = false },
            "/v1/trade/order" => new { order_id = "77", status = Status, symbol = "SPY.US", order_type = "LO", side = "Sell", price = "101", quantity = "3", time_in_force = "GTC", submitted_at = "1700000000", executed_quantity = Filled, executed_price = Avg, charge_detail = new { total_amount = "0", currency = "USD" }},
            _ => throw new Exception("Unexpected fixture request: " + path)
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data }), Encoding.UTF8, "application/json") };
    }
}

sealed class EmptyMaps : IMapFileProvider
{
    public void Initialize(IDataProvider provider) { }
    public MapFileResolver Get(AuxiliaryDataKey key) => MapFileResolver.Empty;
}
