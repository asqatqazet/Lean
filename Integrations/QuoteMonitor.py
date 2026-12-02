from AlgorithmImports import QCAlgorithm, AccountType, BrokerageName, Resolution


class QuoteMonitor(QCAlgorithm):
    """Subscribe to SPY and log the first bar. This example never submits orders."""

    def initialize(self):
        if not self.live_mode:
            # The LEAN repository includes minute data for this week.
            self.set_start_date(2013, 10, 7)
            self.set_end_date(2013, 10, 11)
        if self.get_parameter("broker") == "schwab" and self.get_parameter("mode") == "paper":
            self.set_brokerage_model(BrokerageName.CHARLES_SCHWAB, AccountType.CASH)
        self.spy = self.add_equity("SPY", Resolution.MINUTE).symbol
        self.seen_bar = False

    def on_data(self, data):
        if not self.seen_bar and self.spy in data.bars:
            self.log(f"SPY {self.time} close={data.bars[self.spy].close}")
            self.seen_bar = True
