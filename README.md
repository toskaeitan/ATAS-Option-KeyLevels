# ATAS Option Key Levels

在 ATAS / ATAS X 的期货图表上显示 0 Gamma 和期权关键位。指标自动识别图表品种，ES / MES 使用 SPXW，NQ / MNQ 使用 NDXP。ES 隔夜使用期权行情，NQ 盘前的 0 Gamma 为估算值。

## 构建

安装 Python 3.12、.NET SDK 10.0.100 和 ATAS X。插件构建需要 ATAS X 的参考程序集。自行签发 CR1 时，先按[自托管指南](docs/SELF-HOSTING.zh-CN.md#许可的两种方式)配置发行公钥。

```sh
python3 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt
bash plugin/build.sh
```

## ThetaData OPRA

1. 启动并登录 Theta Terminal v3，然后在仓库根目录运行 `bash scripts/run-engine.sh --provider thetadata`。
2. 将 `plugin/out/CR.OptionKeyLevels.dll` 安装到 ATAS X，在图表上添加 `CR option key levels`。
3. 将本机离线签发的 CR1 填入指标设置。

[ThetaData 设置](docs/THETADATA.zh-CN.md) · [CR1 签发与自托管](docs/SELF-HOSTING.zh-CN.md#许可的两种方式)

期权和期货行情需自行接入。仓库未附开源许可证。
