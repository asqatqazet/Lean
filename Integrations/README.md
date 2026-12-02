# 在本机 LEAN 使用 Schwab 和长桥

在仓库根目录运行 `./trade 券商 模式 [策略.py]`。省略策略时，内置示例订阅 SPY 并记录第一根分钟线，提交订单数为零。按 Ctrl+C 停止策略。券商已收到的有效订单仍由券商管理。

| 命令 | 订单执行 | 账户条件 |
|---|---|---|
| `./trade schwab paper` | Schwab 行情，LEAN 本地模拟撮合。每次启动以 100,000 美元模拟现金开始 | Schwab 行情授权及 QuantConnect 插件许可 |
| `./trade schwab live` | Schwab 实盘账户 | Schwab 交易及行情授权、QuantConnect 插件许可 |
| `./trade longbridge paper` | 长桥券商模拟账户 | 长桥香港或新加坡模拟账户的专用 Access Token |
| `./trade longbridge paper-local` | 长桥行情，LEAN 本地模拟撮合。每次启动以 100,000 美元模拟现金开始 | 使用 `longbridge-live` 中有行情权限的凭据；适用于没有券商模拟盘的美国主体账户 |
| `./trade longbridge live` | 长桥实盘账户 | 有 OpenAPI 交易权限的实盘账户及其 Access Token |

## 首次安装

以下命令适用于使用 Python 3.12 的 x86-64 Ubuntu 或 Linux Mint。在新克隆的仓库根目录运行，系统需提供 `python3.12`、`python3.12-venv`、`libpython3.12`、`curl` 和 `unzip`。

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/lean-dotnet-install.sh
bash /tmp/lean-dotnet-install.sh --channel 10.0 --install-dir "$PWD/.dotnet"
python3.12 -m venv .lean-python
./.lean-python/bin/python -m pip install pandas==2.2.3 wrapt==1.16.0
./.dotnet/dotnet build Launcher/QuantConnect.Lean.Launcher.csproj -c Debug
./Integrations/Schwab/install.sh     # 使用 Schwab 时安装
./Integrations/Longbridge/install    # 使用长桥时安装
./backtest                           # 用仓库自带的样本数据验证 Python 回测
```

## 配置与启动

1. 运行 `./trade --init` 创建仅当前用户可读写的凭据模板，然后编辑 `~/.config/lean-brokers.json`。已有的配置将保留。也可通过同名环境变量提供参数。
2. **Schwab** 填写 `schwab` 部分的 QuantConnect 用户 ID、API Token、组织 ID，以及已获准使用 Trader API 的 Schwab 应用 Key、Secret、账户号码和 HTTPS 回调地址。启动时在浏览器完成授权，然后将完整回调地址粘贴到本机终端。Schwab 的交易 API 不接入 thinkorswim paperMoney。[Schwab 开发者平台](https://developer.schwab.com/products/trader-api--individual) · [QuantConnect 的 Schwab 模拟交易说明](https://www.quantconnect.com/docs/v2/cloud-platform/live-trading/brokerages/charles-schwab#03-Paper-Trading)
3. **长桥** 在开发者中心取得 API Key 模式的 App Key、App Secret 和 Access Token，分别填写 `longbridge-paper` 和 `longbridge-live`。两个账户可以共用应用 Key 与 Secret，Access Token 必须对应各自账户。美国主体（LBUS）没有券商模拟盘。[长桥账户说明](https://open.longbridge.com/docs/qa/general)

```bash
./trade longbridge paper --check             # 离线检查配置，不登录券商
./trade longbridge paper                     # 接收 SPY 行情
./trade longbridge paper /路径/我的策略.py    # 在券商模拟盘运行自己的策略
```

切换实盘时，把命令里的 `paper` 改为 `live`。指定自己的策略后，其中的 `self.market_order(...)`、`self.limit_order(...)` 等会送往所选模式。每次运行的日志在 `trading/<券商>-<模式>/` 下。

长桥适配器面向美股股票及 ETF，支持常规交易时段的市价单、限价单、撤单、限价单修改及成交回报。策略如需历史数据预热，请先将覆盖预热期的数据放入 `Data`。Schwab 模拟盘使用自定义策略时，可在 `initialize` 中调用 `self.set_brokerage_model(BrokerageName.CHARLES_SCHWAB, AccountType.CASH)`，按账户情况选择 `CASH` 或 `MARGIN`。
