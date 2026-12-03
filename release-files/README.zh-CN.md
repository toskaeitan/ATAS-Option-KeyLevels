# ATAS Option Key Levels 插件安装

此发布包只有 ATAS 插件 DLL，不包含期权数据订阅、Python 引擎或许可 token。

1. 先备份已有 `CR.OptionKeyLevels.dll`。macOS 的 `install.command` / Windows 的 `install.bat` 会复制 DLL 到自定义指标目录；运行前自行核对目标位置。
2. 在 ATAS 添加 `CR option key levels`（ES/MES）或 `CR NQ option key levels`（NQ/MNQ）。
3. 新指标默认使用本机 ES `http://127.0.0.1:47615` / NQ `http://127.0.0.1:47616`。需要启动对应引擎，或把“关键位引擎地址”设为自己的已授权服务。既有工作区保存的地址需要自行检查。
4. 填入与本 DLL 发行公钥匹配的有效 CR1 许可。单有 Databento key 不能代替插件许可；API key 只交给引擎，不能填进指标或 URL。

自行使用 Databento OPRA 或自托管引擎，请在项目源码中阅读 `README.md` 和 `docs/SELF-HOSTING.zh-CN.md`。完全独立发行需要自己的公钥、签发许可并重编译 DLL。ATAS 仍需相应期货行情连接以提供图表和基差计算。

署名与程序集身份沿用原项目；本次提取未现场验证 Windows 安装和运行。

以下为继承版本的功能说明（安装和服务接入以以上步骤为准）：

# CR option key levels（ATAS）

在 ATAS X 主图上显示 SPX 0DTE 期权关键位：0Γ·HVL、+Γ、−Γ、C1–C6、P1–P6、Ab1–Ab3、COI/POI、±EM、
Vol GEX 分布。图表加载了几个交易日就显示几天，当日随实时行情每分钟更新。

数值由 OPRA 期权行情本地计算，属于研究注记，不是 Hermes 的数值，也不是交易建议。指标只画图，不下单。

## 安装

**macOS（ATAS X）**：双击 `install.command`（首次可能需要在“系统设置 → 隐私与安全性”中允许运行）。

**Windows（ATAS）**：先完全退出 ATAS，双击 `install.bat`。它会把 DLL 复制到 ATAS 数据目录的
`Indicators` 文件夹（`%APPDATA%\ATAS` 或 `文档\ATAS`）。

然后在 ATAS 中：Indicators → Custom → **CR option key levels**，加到 ES / MES 图表上。

## 许可

没有有效许可时，指标不取数据、不画线，只在图表左下显示“未授权”和本机的**机器码**。

- 把发给你的许可（以 `CR1.` 开头的一行）粘贴到指标设置 → 连接 → **License（许可）**；
- 或保存为文件 `CR-OptionKeyLevels.license`，放在 ATAS 数据目录（macOS：`~/Library/Application Support/ATAS`；Windows：`%APPDATA%\ATAS`）。

许可有到期日；可以只含历史、不含实时；可以绑定机器（申请时提供机器码）。许可由关键位引擎再次校验，
被吊销或到期后引擎不再返回数据。

## 关键位引擎

独立项目默认连接自己的本机引擎；请按本文开头配置对应 ES/NQ 服务与有效许可。
如果给了你另一个地址，填到指标设置 → 连接 → 关键位引擎地址；清空该项会恢复默认地址。
网络请求会跟随系统代理设置。

## 常用设置

- 配色：自动 / 深色 / 浅色（按图表背景）。
- 轨迹样式：热力痕迹 / 细线；各条轨迹可单独开关。
- 标签：墙位档数、Ab、COI/POI、SPOT、±EM、Vol GEX 分布。
- 基差模式：最近 5 分钟中位数（默认）等。
- 适用品种前缀：默认 `ES,MES,SPX`。

要求：ATAS / ATAS X 8.x（.NET 10）。macOS 版在 ATAS X 8.0.15 上构建并实际运行过；Windows 版使用同一个 DLL，
尚未在 Windows 的 ATAS 上实测。
