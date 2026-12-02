"""Line-delimited JSON bridge between LEAN and the official Longbridge quote SDK."""

import json
import os
import sys
import threading
import time
from decimal import Decimal
from functools import cached_property

from longbridge.openapi import Config, OpenApiException, PortfolioContext, QuoteContext, SubType, TradeContext


def make_context(mode):
    if mode not in ("paper", "live"):
        raise ValueError("Expected paper or live")
    prefix = f"LONGBRIDGE_{mode.upper()}_"
    keys = [os.environ[prefix + field] for field in ("APP_KEY", "APP_SECRET", "ACCESS_TOKEN")]
    config = Config.from_apikey(*keys, enable_papertrading=mode == "paper",
                                enable_print_quote_packages=False)
    return QuoteContext(config), ConversionRates(config, is_us=any(key.startswith("us_") for key in keys))


class ConversionRates:
    """Reference marks for LEAN's internal cash conversion subscriptions."""

    def __init__(self, config, is_us):
        self.config = config
        self.is_us = is_us
        self.rates = {}
        self.read_at = 0.0
        self.received_ms = 0

    @cached_property
    def read(self):
        if self.is_us:
            return TradeContext(self.config).us_exchange_rates
        return PortfolioContext(self.config).exchange_rate

    def mark(self, pair):
        if not self.rates or time.monotonic() - self.read_at >= 30:
            rates = {}
            # US responses can contain several marks per pair. Prefer the reference rate.
            rows = sorted(self.read().exchanges, key=lambda r: getattr(r, "spec_key", "") != "reference")
            for row in rows:
                # The broker's rate is BASE per unit of OTHER, e.g. 0.127 USD per HKD.
                value = Decimal(str(row.average_rate or 0))
                if value <= 0 and row.bid_rate and row.offer_rate:
                    value = (Decimal(str(row.bid_rate)) + Decimal(str(row.offer_rate))) / 2
                if value > 0:
                    rates.setdefault((row.other_currency, row.base_currency), value)
            for (base, quote), value in list(rates.items()):
                rates.setdefault((quote, base), 1 / value)
            self.rates = rates
            self.read_at = time.monotonic()
            self.received_ms = time.time_ns() // 1_000_000
        base, quote = pair[:3], pair[3:]
        value = self.rates.get((base, quote))
        if value is None:
            # Some accounts return every currency against a common reporting currency.
            for (source, via), first in self.rates.items():
                if source == base and (via, quote) in self.rates:
                    value = first * self.rates[via, quote]
                    break
        if value is None:
            raise ValueError(f"No Longbridge account conversion rate for {pair}")
        return {"kind": "fx", "symbol": pair, "ms": self.received_ms, "rate": str(value)}


class Feed:
    def __init__(self, context, emit, conversions=None):
        self.context = context
        self.emit = emit
        self.conversions = conversions
        self.books = {}
        self.book_lock = threading.Lock()
        context.set_on_depth(self.on_depth)
        context.set_on_trades(self.on_trades)

    def on_trades(self, symbol, event):
        for trade in event.trades:
            if trade.price > 0 and trade.volume > 0:
                self.emit({"kind": "trade", "symbol": symbol, "ms": int(trade.timestamp.timestamp() * 1000),
                           "price": str(trade.price), "size": trade.volume, "condition": trade.trade_type})

    def on_depth(self, symbol, event):
        # Pushes may update only one side or levels below the top of book.
        with self.book_lock:
            book = self.books.get(symbol)
            if book is None:
                return
            changed = False
            for side, levels in (("bid", event.bids), ("ask", event.asks)):
                level = next((entry for entry in levels if entry.position == 1), None)
                if level is not None:
                    book[side] = str(level.price or 0)
                    book[side + "Size"] = level.volume
                    changed = True
            if changed:
                # The depth protocol provides no exchange timestamp. Use UTC receipt time.
                self.emit({"kind": "quote", "symbol": symbol, "ms": time.time_ns() // 1_000_000, **book})

    def change(self, action, symbol, kind):
        if kind == "fx":
            if action != "unsubscribe":
                self.emit(self.conversions.mark(symbol))
            return
        subtype = {"trade": SubType.Trade, "quote": SubType.Depth}[kind]
        if action == "subscribe":
            if kind == "quote":
                with self.book_lock:
                    self.books[symbol] = {"ask": "0", "askSize": 0, "bid": "0", "bidSize": 0}
            try:
                self.context.subscribe([symbol], [subtype])
            except Exception:
                if kind == "quote":
                    with self.book_lock:
                        self.books.pop(symbol, None)
                raise
        elif action == "unsubscribe":
            self.context.unsubscribe([symbol], [subtype])
            if kind == "quote":
                with self.book_lock:
                    self.books.pop(symbol, None)
        else:
            raise ValueError("Unknown subscription action")


def main(mode):
    write_lock = threading.Lock()

    def emit(message):
        with write_lock:
            sys.stdout.write(json.dumps(message, separators=(",", ":")) + "\n")
            sys.stdout.flush()

    feed = None
    for line in sys.stdin:
        request = json.loads(line)
        reply = {"id": request["id"]}
        try:
            if request["action"] == "connect":
                context, conversions = make_context(mode)
                # The SDK connects lazily. Fetch the authenticated quote level before acknowledging.
                context.quote_level()
                feed = Feed(context, emit, conversions)
            else:
                feed.change(request["action"], request["symbol"], request["kind"])
        except OpenApiException as exc:
            # Include the broker's error and trace codes, never credentials or signed HTTP headers.
            reply["error"] = f"Longbridge SDK {exc.kind}, code={exc.code}, trace={exc.trace_id}"
        except (KeyError, ValueError) as exc:
            reply["error"] = str(exc)
        except Exception as exc:
            reply["error"] = type(exc).__name__
        emit(reply)


if __name__ == "__main__":
    main(sys.argv[1])
