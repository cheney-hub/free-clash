# free-clash

本项目发布由 `V2RaySubUpdater` 自动生成的免费节点订阅：

- `subscription.txt`：Base64 编码的 V2Ray/V2RayN/v2rayNG/NekoBox/Shadowrocket 订阅。
- `free_clash.yaml`：由同一批最终节点生成的 Clash Meta / Mihomo / Clash Verge / Stash 配置。

订阅地址：

```text
https://raw.githubusercontent.com/cheney-hub/free-clash/main/subscription.txt
https://cdn.jsdelivr.net/gh/cheney-hub/free-clash@main/subscription.txt
https://ghfast.top/https://raw.githubusercontent.com/cheney-hub/free-clash/main/subscription.txt
```

Clash 地址：

```text
https://raw.githubusercontent.com/cheney-hub/free-clash/main/free_clash.yaml
https://cdn.jsdelivr.net/gh/cheney-hub/free-clash@main/free_clash.yaml
https://ghfast.top/https://raw.githubusercontent.com/cheney-hub/free-clash/main/free_clash.yaml
```

> 国内网络优先使用 jsDelivr 或 ghfast 镜像；GitHub raw 直连可能被阻断。

## 项目内容

| 文件 | 说明 |
|---|---|
| `V2RaySubUpdater.exe` | 已编译的可执行程序，手动运行一次即更新并发布 |
| `V2RaySubUpdaterActive.cs` | 主动发现版完整源码（单文件 C#） |
| `V2RaySubUpdaterLegacy.cs` | 固定来源旧版源码，留作对照 |
| `config.example.json` | 配置模板，Token 为空 |
| `使用说明.md` | 中文详细说明 |
| `subscription.txt` / `free_clash.yaml` | 最新生成结果 |
| `V2RaySubUpdater_*.zip` | 完整分发包；也可从 [Release](https://github.com/cheney-hub/free-clash/releases/tag/v2026.11.28) 下载 |

## 快速使用

1. 从 Release 或仓库下载 `V2RaySubUpdater_*.zip` 并解压。
2. 把 `config.example.json` 复制为 `config.json`。
3. 推荐用环境变量提供 Token，避免密钥落盘：

   ```bat
   set GITHUB_TOKEN=你的FineGrainedToken
   V2RaySubUpdater.exe
   ```

4. 只重新发布已有结果（不重新搜索）：

   ```bat
   V2RaySubUpdater.exe --publish-only
   ```

程序会主动搜索 GitHub、DuckDuckGo、Bing、Google 和种子站点，只接受今天/昨天日期的来源，解析 V2Ray 链接与 Clash YAML，按启发式质量分和实测 TCP 延迟排序后，同时生成上述两个文件。

## Token 与隐私

- 仓库中**没有**任何 GitHub Token。`config.example.json` 的 `githubToken` 为空。
- 本地 `config.json` 已在 `.gitignore` 中；请不要提交或分享它。
- 程序优先读取环境变量 `GITHUB_TOKEN` / `V2RAY_GITHUB_TOKEN`，其次才读取本地 `config.json`。
- Token 所需权限：Fine-grained token，仅授权 `cheney-hub/free-clash`，Repository permissions → **Contents: Read and write**。
- Fine-grained token 通常不能创建 Gist，请使用默认 `publishTarget=repo`。

## 说明与限制

- “中国境内可用”只是启发式判断（TLS/Reality、WebSocket、CDN 等），没有大陆实测。
- 免费公开节点不可信，请勿用于银行、私人账号或敏感流量。
- 搜索引擎和上游站点会变化；配置中的 `engines`、`queries`、`seeds` 可随时调整，无需重新编译。

源码基于 .NET Framework 4.0，可用以下命令自行编译：

```bat
csc /target:exe /out:V2RaySubUpdater.exe /r:System.Web.dll /r:System.Web.Extensions.dll /r:System.Core.dll V2RaySubUpdaterActive.cs
```
