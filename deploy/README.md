# 可选自有服务器部署

本目录保留原 SSH/systemd/Caddy 与 Docker 模板，未执行部署或联网验证。
先阅读 [自托管指南](../docs/SELF-HOSTING.zh-CN.md)。

复制 `.env.example` 为本目录 `.env`，权限设为 600，填入自己的 SERVER_HOST、SERVER_USER、ENGINE_DOMAIN 和 DATABENTO_OPRA_API_KEY。主机/域名默认均为空；脚本不读取母项目凭据。ENGINE_PYTHON 默认指向本项目 `.venv/bin/python`。LICENSE_DIR 默认只使用本项目公开验证公钥；不得填写含私钥的发行目录。

`deploy.sh` 会通过 SSH 安装依赖、同步 engine、创建 SPXW systemd 服务并覆盖服务器 Caddy 配置，只有决定修改自己的服务器后才运行。NDXP 第二进程和 TLS 路由需单独配置。ATAS_OPTION_ARCHIVE / LOCAL_LEVELS 仅在显式设置时提供自己的历史种子缓存，没有市场数据随代码附送。

Dockerfile / docker-compose.yml 是未运行验证的替代方案，默认仅 SPXW。API 签名验证、历史费用上限、每许可速率与设备限制沿用引擎实现。远端只需要 public.json / revoked.txt，不应上传发行私钥。
