# ATAS Option Key Levels

独立的 **ATAS / ATAS X 自定义指标项目**。指标列表添加一次 `CR option key levels`，它会按图表品种自动为 ES/MES 选用 SPXW，为 NQ/MNQ 选用 NDXP。它需要 ATAS 图表；不是独立交易终端或网页。

从 ChronoTrading-Platform 的 `tools/atas_gex` 提取，源版本和逐文件摘要在 [提取清单](docs/extraction-manifest.json)。原计算、数据列、排名、基差映射、显示防抖、CR1 签名验证保留。留空引擎地址时，ES/NQ 分别使用 `http://127.0.0.1:47615` / `http://127.0.0.1:47616`；已有 ATAS 工作区中保存的 URL 不会被覆盖，需要用户自行改为自己的服务。

## 模块

- `plugin/`：ATAS 指标、图表展示、核心逻辑和离线 C# 测试。程序集身份仍为 `CR.OptionKeyLevels, Version=1.2.0.0`。
- `engine/`：SPXW / NDXP 的 Databento OPRA 计算、HTTP API、恢复、授权、可选归档导入和对账；仅附公开验证公钥和人工合成测试夹具。
- `native/`：macOS NQ 引擎控制窗口、钥匙串存取和健康状态。不是独立图表程序。
- `deploy/`：用户自己服务器的 SSH/systemd/Caddy 与 Docker 模板；运行部署脚本会修改指定服务器，本次提取没有部署。
- `release-files/`、`package-release.sh`：插件安装说明和发布包入口。

## 构建与离线验证

需要 .NET SDK **10.0.100**（`global.json`），以及已安装 ATAS X 的参考程序集。使用自己的路径：

```sh
ATAS_DOTNET=/path/to/dotnet bash plugin/build.sh
# ATAS 安装路径不同：
ATAS_BUNDLE='/path/to/ATAS/MonoBundle' ATAS_DOTNET=/path/to/dotnet bash plugin/build.sh
```

脚本也识别 PATH 上的 dotnet、`TT_DOTNET_TOOLCHAIN` 和 `~/.local/share/atas-gex-build/toolchain`。构建使用清空 NuGet 源的配置，读取 ATAS 参考 DLL，不复制它们。产物是 `plugin/out/CR.OptionKeyLevels.dll`；脚本不会安装插件。没有 ATAS 的机器可以只运行 `bash scripts/test-core.sh`。

引擎建议 Python 3.12，依赖 pins 在 `deploy/requirements.txt`；创建自己的隔离环境：

```sh
python3 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt
bash scripts/test.sh
```

`ATAS_OPTION_PYTHON=/path/to/python bash scripts/test.sh` 可复用已安装的解释器，测试包括合成期权链、恢复、品种拒绝、冻结 ES 对账夹具、C# 核心和 Swift 健康状态。HTTP 测试只连接临时回环服务，不连接 Databento；不需要真实 API key。macOS 启动器可只编译而不启动：

```sh
mkdir -p .build
swiftc -O native/NqEngineLauncher.swift native/HealthStatus.swift native/OPRAKeyStore.swift -o .build/nq-launcher
```

## 使用自己的 OPRA 和自己的引擎

可以在本机或自有服务器运行，无需访问原合作方服务。**购买 OPRA 不能代替插件许可，也不能代替 ATAS 期货图表行情。** 现有 DLL 信任固定发行方公钥：已有有效 CR1 许可可配合本机相同公钥使用；完全自行发行许可需选择自己的公钥并重编译 DLL。流程、真实数据依赖和服务器示例见 [自托管指南](docs/SELF-HOSTING.zh-CN.md)。

本机引擎示例（启动会访问真实数据源）：

```sh
cp .env.example .env
chmod 600 .env
# 自行编辑 .env，填入自己的 Databento OPRA API key
bash scripts/run-engine.sh --env "$PWD/.env" --underlying SPXW
# 另一个进程用于 NQ：
bash scripts/run-engine.sh --env "$PWD/.env" --underlying NDXP
```

默认仅绑定回环；历史请求费用上限仍为 USD 0.00，超限拒绝。该上限不是实时订阅、账户或交易所费用的总预算。只有显式传入 `--max-cost` 才改变历史下载上限。引擎启动不证明账户对所需历史/实时 schema 有权限。

### Massive OPRA

本机终端入口支持 `--provider massive`。从进程环境或 `--env` 指定的仓库外文件提供 `MASSIVE_API_KEY`。第三方代理还需显式传入它提供的 REST 和 WebSocket 地址（WebSocket 基地址不含 `/options`）。例如，在两条终端分别启动：

```sh
bash scripts/run-engine.sh --provider massive --env ~/.config/atas-massive.env \
  --massive-rest "$MASSIVE_REST_URL" --massive-ws "$MASSIVE_WS_URL" --underlying SPXW
bash scripts/run-engine.sh --provider massive --env ~/.config/atas-massive.env \
  --massive-rest "$MASSIVE_REST_URL" --massive-ws "$MASSIVE_WS_URL" --underlying NDXP
```

代理地址通过 `--massive-rest` / `--massive-ws` 或进程环境中的 `MASSIVE_REST_URL` / `MASSIVE_WS_URL` 提供。当前两条引擎分别订阅各自最近到期的合约。每个合约需要一个成交频道和一个盘口频道，盘口连接默认每条最多 1,000 张，代理还可能限制每用户的总频道数量。额度不足会在本机 `/v1/health` 报错。

Massive 的成交和盘口按时间对齐，历史未平仓量按前一交易日取值。日内启动时一边订阅实时流，一边通过 REST 补开盘到接通之间的数据，补齐后发布关键位。缓存与 Databento 分开存放。ATAS 的 ES / NQ 服务地址和 CR1 许可流程沿用原设置。

NQ macOS 启动器使用本项目 `.venv/bin/python`（可用 `CR_NQ_PYTHON` 或 `ATAS_OPTION_PYTHON` 指定），自行编译后保存在 `~/.local/share/atas-option-keylevels/`。新项目使用独立钥匙串 service，不读取旧启动器已保存的 key；首次需自行输入。关闭窗口仅隐藏，退出才停止它拥有的子进程。详见 [NQ 功能说明](NQ-README.zh-CN.md)。

### ThetaData OPRA

登录本机 Theta Terminal v3 后，从仓库根目录启动引擎：

```bash
bash scripts/run-engine.sh --provider thetadata
```

同一进程启动 ES（SPXW，`127.0.0.1:47615`）和 NQ（NDXP，`127.0.0.1:47616`），共用 Terminal 的一条行情连接。用 `--underlying SPXW` 或 `--underlying NDXP` 可单独启动其中一套。有旧引擎占用相同端口时，先退出旧引擎。ThetaData 凭证由 Terminal 管理，ATAS 继续使用 CR1 许可。历史补数和实时行情权限见 [ThetaData 接入说明](docs/THETADATA.zh-CN.md)。

## 数据、许可与安装

- 默认运行数据：`~/.local/share/atas-option-keylevels/`，NDXP 在其 `NDXP/` 子目录；`--data` 或 `ATAS_OPTION_DATA` 可改位置。
- 默认服务器验证公钥：`engine/public-license/public.json`；`--license-dir` 可指定公钥/撤销列表。发行私钥默认在仓库外 `~/.local/share/atas-option-keylevels/issuer/`；本项目没有复制任何私钥、已发许可、账户、行情归档或本地状态。
- 可选作者归档使用 `ATAS_OPTION_ARCHIVE=/explicit/path`。对账还需 `ATAS_OPTION_RESEARCH=/explicit/path` 中原准备好的表；这些真实市场数据没有附送，没有归档时对账命令会报缺少输入。
- 如决定安装，在自行备份已有 DLL 后运行 `./install-plugin.command`。发布包用 `./package-release.sh` 构建。两者都未在提取过程中运行；Windows 安装模板保留但未验证 Windows 运行。
- 继承的原发布说明和历史测量保存在 [原 README](docs/UPSTREAM-README.md)，是旧版本历史记录，不代表本项目新的现场验证。当前验证记录见 [VALIDATION.md](docs/VALIDATION.md)。

项目所有者已确认此仓库的源码公开发布权。仓库未附开源许可证。CR1 用于指标与引擎的数据访问验证。行情数据、第三方程序集和运行凭证由使用者自行取得。
