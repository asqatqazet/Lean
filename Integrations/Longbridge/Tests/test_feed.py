"""Offline regression tests for SDK callbacks and paper/live configuration."""

import io
import json
import os
import sys
import unittest
from contextlib import redirect_stdout
from datetime import datetime, timezone
from decimal import Decimal
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import longbridge_feed as sdk


class FeedTest(unittest.TestCase):
    def setUp(self):
        self.context = Mock()
        self.events = []
        self.feed = sdk.Feed(self.context, self.events.append)

    def test_book_deltas_and_unsubscribe(self):
        self.feed.change("subscribe", "SPY.US", "quote")
        self.context.subscribe.assert_called_once_with(["SPY.US"], [sdk.SubType.Depth])
        level = lambda pos, price: SimpleNamespace(position=pos, price=Decimal(price), volume=10)
        self.feed.on_depth("SPY.US", SimpleNamespace(bids=[level(1, "500.01")], asks=[]))
        self.feed.on_depth("SPY.US", SimpleNamespace(bids=[], asks=[level(2, "505")]))
        self.feed.on_depth("SPY.US", SimpleNamespace(bids=[], asks=[level(1, "500.09")]))
        self.assertEqual(len(self.events), 2)
        self.assertEqual((self.events[-1]["bid"], self.events[-1]["ask"]), ("500.01", "500.09"))
        self.feed.change("unsubscribe", "SPY.US", "quote")
        self.context.unsubscribe.assert_called_once_with(["SPY.US"], [sdk.SubType.Depth])
        self.feed.on_depth("SPY.US", SimpleNamespace(bids=[level(1, "510")], asks=[]))
        self.assertEqual(len(self.events), 2)

    def test_trade_time_price_and_quantity(self):
        self.feed.change("subscribe", "SPY.US", "trade")
        self.context.subscribe.assert_called_once_with(["SPY.US"], [sdk.SubType.Trade])
        t = SimpleNamespace(timestamp=datetime(2024, 7, 1, 13, 30, tzinfo=timezone.utc),
                            price=Decimal("165.99"), volume=4, trade_type="I")
        self.feed.on_trades("SPY.US", SimpleNamespace(trades=[t]))
        self.assertEqual(self.events, [dict(kind="trade", symbol="SPY.US", ms=1719840600000,
                                          price="165.99", size=4, condition="I")])

    def test_paper_and_live_select_separate_credentials(self):
        env = {f"LONGBRIDGE_{mode}_{field}": mode + field for mode in ("PAPER", "LIVE")
               for field in ("APP_KEY", "APP_SECRET", "ACCESS_TOKEN")}
        for mode in ("paper", "live"):
            with self.subTest(mode=mode), patch.dict(os.environ, env, clear=True), \
                 patch.object(sdk, "Config") as config, patch.object(sdk, "QuoteContext"):
                sdk.make_context(mode)
                config.from_apikey.assert_called_once_with(
                    mode.upper() + "APP_KEY", mode.upper() + "APP_SECRET", mode.upper() + "ACCESS_TOKEN",
                    enable_papertrading=(mode == "paper"), enable_print_quote_packages=False)

    def test_protocol_acknowledges_after_sdk_acceptance(self):
        requests = [dict(id=1, action="connect"), dict(id=2, action="subscribe", symbol="SPY.US", kind="trade")]
        stream = io.StringIO("".join(json.dumps(r) + "\n" for r in requests))
        output = io.StringIO()
        with patch.object(sdk, "make_context", return_value=(self.context, Mock())), patch("sys.stdin", stream), redirect_stdout(output):
            sdk.main("paper")
        self.assertEqual([json.loads(s) for s in output.getvalue().splitlines()], [{"id": 1}, {"id": 2}])
        self.context.quote_level.assert_called_once()
        self.context.subscribe.assert_called_once()

    def test_account_conversion_direction_cross_rate_and_no_unknown_mark(self):
        rows = [SimpleNamespace(base_currency="USD", other_currency="HKD", average_rate="0.125"),
                SimpleNamespace(base_currency="USD", other_currency="SGD", average_rate="0.80")]
        rates = sdk.ConversionRates(None, is_us=False)
        rates.read = Mock(return_value=SimpleNamespace(exchanges=rows))
        base = rates.mark("HKDUSD")
        inverse = rates.mark("USDHKD")
        self.assertEqual(Decimal(base["rate"]), Decimal("0.125"))
        self.assertEqual(Decimal(inverse["rate"]), Decimal(8))
        self.assertEqual(Decimal(rates.mark("SGDHKD")["rate"]), Decimal("6.4"))
        self.assertEqual(inverse["ms"], base["ms"])
        with self.assertRaisesRegex(ValueError, "EURJPY"):
            rates.mark("EURJPY")
        rates.read.assert_called_once()


if __name__ == "__main__":
    unittest.main()
