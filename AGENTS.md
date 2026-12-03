# ATAS Option Key Levels development

This is the extracted ATAS / ATAS X indicator and its OPRA service, not the parent native trading terminal or a website. Keep the source assembly identity and ES/NQ mapping, ranks, cut causality, data columns, source identities, licensing checks and cost admission unchanged unless explicitly requested.

Use `README.md` and `docs/SELF-HOSTING.zh-CN.md` for current independent setup; `docs/UPSTREAM-README.md` records source history only. Verify affected changes with `scripts/test.sh`; compile the plugin with `plugin/build.sh` against actual ATAS references before claiming a plugin build. Do not claim real-data entitlement, Windows runtime, chart rendering or deployment from offline tests.

Never import API keys, issuer private keys, issued licences, account data, raw purchased data, parent caches or runtime state into the repository. Own-issuer configuration accepts a public key only. Running install scripts changes the user's ATAS installation; deployment scripts change servers. Require explicit user intent for those actions. Do not install, deploy, push or modify the parent repository as part of ordinary local work.
