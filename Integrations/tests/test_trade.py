"""Verify the exec boundary with an offline stand-in for the LEAN process."""

import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]


class RoutingTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        for path in ("trade", "Integrations/QuoteMonitor.py", "Integrations/Schwab/authorize.py",
                     "Integrations/credentials.example.json"):
            target = self.root / path
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ROOT / path, target)
        launcher = self.root / "Launcher/bin/Debug"
        launcher.mkdir(parents=True)
        for name in ("QuantConnect.Brokerages.Longbridge.dll", "QuantConnect.Brokerages.CharlesSchwab.dll",
                     "QuantConnect.Lean.Launcher.dll", "longbridge_feed.py"):
            (launcher / name).touch()
        python = self.root / ".lean-python/bin/python"
        python.parent.mkdir(parents=True)
        python.touch()
        dotnet = self.root / ".dotnet/dotnet"
        dotnet.parent.mkdir()
        dotnet.write_text(
            "#!/usr/bin/env python3\n"
            "import json, os, sys\n"
            "with open(sys.argv[-1]) as file: config = json.load(file)\n"
            "print(json.dumps([config, sys.argv, {k: v for k, v in os.environ.items() "
            "if k.startswith(('LONGBRIDGE_', 'SCHWAB_', 'QC_API_TOKEN'))}]))\n"
        )
        dotnet.chmod(0o700)
        self.path = self.root / "private/credentials.json"
        self.cli("--init")
        self.values = json.loads(self.path.read_text())
        for group, fields in self.values.items():
            for key in fields:
                fields[key] = "123" if key == "QC_USER_ID" else "fixture-" + group + "-" + key
        self.path.write_text(json.dumps(self.values))

    def cli(self, *args, **env):
        return subprocess.run(
            [self.root / "trade", "--credentials", self.path, *args],
            env={"PATH": os.defpath, **env}, capture_output=True, text=True
        )

    def test_routes_and_credential_isolation(self):
        for broker in ("schwab", "longbridge"):
            for mode in ("paper", "live"):
                with self.subTest(broker=broker, mode=mode):
                    result = self.cli(broker, mode, SCHWAB_AUTHORIZATION_CODE="fixture-once",
                                      LONGBRIDGE_LIVE_ACCESS_TOKEN="fixture-env-live")
                    self.assertEqual(result.returncode, 0, result.stderr)
                    config, argv, env = json.loads(result.stdout.splitlines()[-1])
                    self.assertTrue(config["live-mode"])
                    self.assertEqual(Path(config["algorithm-location"]).name, "QuoteMonitor.py")
                    self.assertNotIn("fixture", " ".join(argv))
                    if broker == "longbridge":
                        self.assertEqual(config["longbridge-mode"], mode)
                        self.assertEqual(config["live-mode-brokerage"], "LongbridgeBrokerage")
                        self.assertEqual(config["data-queue-handler"], ["LongbridgeDataQueueHandler"])
                        self.assertEqual(config["transaction-handler"], "BrokerageTransactionHandler")
                        section = self.values[f"longbridge-{mode}"].copy()
                        if mode == "live":
                            section["LONGBRIDGE_LIVE_ACCESS_TOKEN"] = "fixture-env-live"
                        self.assertEqual(env, section)
                    else:
                        self.assertEqual(env, {})
                        self.assertEqual(config["data-queue-handler"], ["CharlesSchwabBrokerage"])
                        self.assertEqual(config["charles-schwab-authorization-code-from-url"], "fixture-once")
                        self.assertEqual(config["live-mode-brokerage"],
                                         "PaperBrokerage" if mode == "paper" else "CharlesSchwabBrokerage")
                        self.assertEqual(config["transaction-handler"],
                                         "BacktestingTransactionHandler" if mode == "paper" else "BrokerageTransactionHandler")

    def test_paper_cannot_inherit_live_token(self):
        del self.values["longbridge-paper"]["LONGBRIDGE_PAPER_ACCESS_TOKEN"]
        self.path.write_text(json.dumps(self.values))
        result = self.cli("longbridge", "paper", LONGBRIDGE_LIVE_ACCESS_TOKEN="fixture-real")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("LONGBRIDGE_PAPER_ACCESS_TOKEN", result.stderr)
        self.assertNotIn("fixture-real", result.stderr)
        self.assertFalse((self.root / "trading").exists())

    def test_longbridge_local_paper_uses_live_quotes_and_local_execution(self):
        run = self.cli("longbridge", "paper-local")
        self.assertEqual(run.returncode, 0, run.stderr)
        config, _, env = json.loads(run.stdout.splitlines()[-1])
        self.assertEqual(config["live-mode-brokerage"], "PaperBrokerage")
        self.assertEqual(config["transaction-handler"], "BacktestingTransactionHandler")
        self.assertEqual(config["data-queue-handler"], ["LongbridgeDataQueueHandler"])
        self.assertEqual(config["live-cash-balance"], [{"currency": "USD", "amount": 100000}])
        self.assertEqual(config["longbridge-mode"], "live")
        self.assertEqual(env, self.values["longbridge-live"])

    def test_init_preserves_private_file_and_check_does_not_deploy(self):
        self.assertEqual(self.cli("--init").returncode, 0)
        self.assertEqual(json.loads(self.path.read_text()), self.values)
        self.assertEqual(self.path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(self.cli("schwab", "live", "--check").returncode, 0)
        self.assertFalse((self.root / "trading").exists())


if __name__ == "__main__":
    unittest.main()
