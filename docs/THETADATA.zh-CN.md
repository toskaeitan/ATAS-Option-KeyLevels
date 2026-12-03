# ThetaData 接入评估

查阅日期为 2026-12-03。ES 使用 `SPXW` 指数期权，NQ 使用 `NDXP` 指数期权，各取最近到期的期权链。已在 macOS 本机验证 Options Standard 账户能在同一条连接订阅这两条链的成交与报价。开盘后的数据完整性、延迟和长时间运行需通过实际会话检验。

## 套餐与容量

ThetaData **Options Standard** 按月标价 **80 美元**，提供实时 OPRA 期权数据。盘口和逐笔成交分别有 **10,000** 和 **15,000** 个同时订阅的合约额度。系统预留的 6,000 个成交与盘口频道等于两类各 3,000 个合约，均在文档额度内。Standard 有 4 路账户级 REST 请求并发。Options Value 提供实时快照但没有逐笔或盘口 WebSocket 订阅，Options Pro 的全市场成交流和 Flat Files 超出两条最近到期链的需求。 [官方价格](https://thetadata.net/subscribe) · [套餐权限](https://thetadata.net/docs/Articles/Getting-Started/Subscriptions.html) · [REST 并发](https://thetadata.net/docs/Articles/Data-And-Requests/Concurrent-Requests.html)

官方期权代码表列出 `SPXW` 和午后结算的 `NDXP`，官方 FAQ 明确提供 NDX 与 NDXP 期权。当前引擎以期权报价估算指数价格，ES/NQ 期货价格来自 ATAS 图表，按现有算法只需要 Options 套餐。 [期权代码](https://thetadata.net/docs/Articles/Data-And-Requests/Symbology.html) · [官方 FAQ](https://www.thetadata.net/faq) · [现有数据流](SELF-HOSTING.zh-CN.md)

## 接口映射

| 引擎输入 | ThetaData 接口 |
| --- | --- |
| 最近到期合约和行权价 | `/v3/option/list/expirations`、`/v3/option/list/strikes`，用 `/v3/option/list/contracts/quote` 对照盘中实际出现的合约 |
| 历史及盘中补数中的逐笔成交与成交时 NBBO | `/v3/option/history/trade_quote`，每个根代码和到期日批量请求 |
| 历史及盘中补数中的分钟末 NBBO | `/v3/option/history/quote`，指定 `interval=1m` |
| 逐合约未平仓量 | `/v3/option/history/open_interest`，通常约 06:30 ET 发布前一交易日收盘的 OI，按发布时间选取开盘前可知的记录 |
| 实时逐笔成交及盘口 | 连接同一 Theta Terminal 的本地 WebSocket，按合约订阅 TRADE 和 QUOTE |

[合约列表](https://thetadata.net/docs/operations/option_list_contracts.html) · [行权价列表](https://thetadata.net/docs/operations/option_list_strikes.html) · [成交与盘口历史](https://thetadata.net/docs/operations/option_history_trade_quote.html) · [分钟盘口历史](https://thetadata.net/docs/operations/option_history_quote.html) · [未平仓量历史](https://thetadata.net/docs/operations/option_history_open_interest.html) · [盘口流](https://thetadata.net/docs/Streaming/US-Options/Quote-Stream.html) · [成交流](https://thetadata.net/docs/Streaming/US-Options/Trade-Stream.html)

## 接入和验证

使用 macOS 上的 Theta Terminal v3 和 Java 21+ 时，默认 REST 地址为 `http://127.0.0.1:25503`，流式行情为 `ws://127.0.0.1:25520/v1/events`。单个 Terminal 的 WebSocket 只允许一个本地客户端连接。适配器在同一条连接上收取两套行情，再按根代码送入 ES/NQ 计算和 ATAS 本机接口。启动命令见 [README](../README.md#thetadata-opra)。ThetaData 请求成功回执只证明订阅请求被接受，需核对开盘后两根代码确有逐笔和盘口记录。 [终端配置](https://thetadata.net/docs/Articles/Getting-Started/Getting-Started.html) · [WebSocket 连接](https://thetadata.net/docs/Streaming/Getting-Started.html) · [订阅回执](https://thetadata.net/docs/Streaming/Verify-Stream-Requests.html)

常规盘缺分钟时保留已发布数据并继续补齐。半日市的收盘时间以 ThetaData 日历为准。ES 隔夜接收逐分钟核对期权合约的报价覆盖，缺段继续补取。报价齐全时，接口未提供可区分独立成交漏报与实际无成交的水位。

NQ 盘前快照在相邻两次读取一致后保存。未平仓量在发布窗口内继续刷新，估算只使用对应时点已经可知的输入。ThetaData 各接口的时间戳和盘口配对口径可能与其他供应商有差异。
