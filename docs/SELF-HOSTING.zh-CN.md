# 自有数据和自托管

## 数据链与边界

ATAS 的图表行情 → 指标读取期货图表价格；指标 → 用户配置的 `/v1/levels`；Python 引擎 → Databento `OPRA.PILLAR`。OPRA API key 只交给引擎，指标发送 CR1 许可及机器码，不发送 OPRA key。

引擎使用 SPXW.OPT / NDXP.OPT 父品种，最近到期合约的 definition、statistics/OI、tcbbo 和 cbbo-1m 数据。源代码在 `engine/feed.py`。spot 来自期权 Call/Put 报价的 parity 估算，并非另外购买的官方 SPX/NDX 指数现价。缺失 OI、稀疏报价、恢复及品种校验继续按原算法处理，不提供全日/节假日的额外保证。

用户需向 Databento 确认所选品种、schema、历史与实时权限和可能的交易所许可/费用。项目未调用真实账户进行权益验证。OPRA 不提供本插件所需的 ES/NQ 图表期货价格；ATAS 仍需用户自己的相应数据连接（如已有期货行情商）。基差使用图表切点价格减期权估算 spot，默认最近五分钟中位数。不存在从合作方另外取得“基差接口”的代码依赖。

## 许可的两种方式

1. 继续使用已有有效 CR1 许可和随项目提供的公开验证公钥：自己的引擎默认使用该公钥，指标设置填入自己的引擎地址。无须原服务在线，但已发许可的签名、到期、机器绑定及 live 限制仍生效；本项目不附许可 token。自行维护撤销列表，原服务撤销状态不会自动同步。
2. 完全独立发行：自己生成发行密钥，修改此 fork 的公开信任锚并重编译。不会关闭或绕过验证；同一 DLL 只信任一组发行公钥。该发行流程不能生成对旧 DLL 有效的原发行方许可。

以下命令仅供用户主动执行；提取过程中未生成发行私钥或许可：

```sh
# 私钥必须保留在仓库外；keygen 拒绝覆盖已有密钥
.venv/bin/python engine/license.py --dir "$HOME/.local/share/atas-option-keylevels/issuer" keygen
# 工具只接受 public.json；拒绝含私钥字段的文件；仅更新源代码中的两项公钥常量及服务器公钥
.venv/bin/python scripts/configure-issuer.py "$HOME/.local/share/atas-option-keylevels/issuer/public.json"
bash plugin/build.sh
.venv/bin/python engine/license.py --dir "$HOME/.local/share/atas-option-keylevels/issuer" issue --name 'Your name' --exp 2027-01-31
```

把新 DLL 安装到自己的 ATAS，把生成的 CR1 token 填入指标。服务器使用同一公开公钥即可，不应接收私钥。`--machine` 可绑定指标显示的机器码，`--no-live` 发行仅历史许可。撤销用 `license.py --dir /issuer/path revoke <id>`；同步对应的 `revoked.txt` 到服务器验证目录。保管好私钥；重新生成会使旧许可在新公钥下失效。

已有 `--no-license` 只允许引擎绑定回环，属于本地开发服务选项；它不会解除 DLL 自身的签名验证，因此不是无需许可的完整用户流程。

## 本地运行

按 [README](../README.md#构建) 创建 Python 环境。使用 Databento 时，将 `.env.example` 复制到 `.env`，设置文件权限为 `600`，再填入自己的 Databento OPRA key。`scripts/run-engine.sh --env "$PWD/.env" --underlying SPXW` 服务 ES，另一个进程的 `--underlying NDXP` 服务 NQ。两者使用不同端口和缓存子目录。

NQ 图形启动器也可运行 `./launch-engine-nq.command`，使用独立的本机钥匙串条目；首次要自己输入 key。它固定使用仓库内公开验证公钥，本地默认零历史费用上限；无需复制明文 `.env` 给启动器。

## 自有服务器

可直接在自有 Linux/macOS 主机创建 Python 环境，以服务管理器提供 `DATABENTO_OPRA_API_KEY`，显式配置：

```sh
/path/to/python engine/server.py --underlying SPXW --host 127.0.0.1 --port 47615 --env '' --data /srv/atas-option-data --license-dir /srv/atas-public-license --max-cost 0
/path/to/python engine/server.py --underlying NDXP --host 127.0.0.1 --port 47616 --env '' --data /srv/atas-option-data --license-dir /srv/atas-public-license --max-cost 0
```

两个端口由自己的 TLS 代理暴露为不同主机名或正确的路径路由，指标“关键位引擎地址”填写对应 URL。NDXP 请求包含品种身份，不会把 SPX 服务当作 NDXP。公开验证目录只放 `public.json` 和可选 `revoked.txt`。不要把发行目录挂到服务器。

`deploy/.env.example` 为可选 SSH 自动部署模板，所有主机和 key 值都留空。该脚本目前部署一个默认 SPXW 进程；NQ 第二进程/TLS 路由需自行按上例配置。Docker 模板也是单 SPXW 实例，未在本机运行验证。Docker 使用以 engine 用户拥有的命名数据卷，并默认从镜像内 `engine/public-license` 读取公钥；自己的公钥须在构建镜像前配置好。需要动态撤销时，可将只含公钥/撤销列表的目录只读挂载到 `/app/engine/public-license`。`deploy/deploy.sh` 会安装系统包、覆盖目标 Caddy 配置并重启服务，只有明确决定部署到自己的服务器时才运行。

`ATAS_OPTION_ARCHIVE` 和 `LOCAL_LEVELS` 仅在显式提供时用于部署种子缓存；没有它们也可从自己的数据权限计算历史。不要把采购数据随 GitHub fork 再分发。没有连接伙伴服务器或真实 Databento 账户进行本次验证，端到端实时显示需用户安装和授权后另验。
