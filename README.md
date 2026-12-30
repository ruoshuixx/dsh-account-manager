# AI 账号管理（AI Account Manager，原 DSH 账号管理）

给 **Codex、OpenCode、Pi、Oh My Pi（OMP）和 Hermes** 用的桌面工具：管理 ChatGPT 登录和自定义 API、配置账号池、查询额度和导入导出账号文件。
**同一套 C# / Avalonia 代码，在 Windows 与 Ubuntu 桌面上运行**，界面完全一致。

- 技术栈：.NET 8 + Avalonia 11。
- 许可证：[MIT](LICENSE)。
- 下载：[GitHub Releases](https://github.com/ruoshuixx/dsh-account-manager/releases/latest)（Windows 单文件 exe；Ubuntu / Debian 的 .deb 安装包）。仓库名、程序文件名、安装包名、数据目录都没有变，旧版本可以直接在程序里升级。

> **声明**：这是个人开发的非官方工具。账号令牌和 API Key 是敏感信息，请妥善保管导出的文件。

## 它能做什么

- **读取目标配置**：用左侧图标选择目标后自动读取。连接状态在底栏，路径和数量在「日志」中；读取不会推送更改。
- **外观**：左侧底部打开「设置 → 外观」，可选「跟随系统」（默认）、「浅色」或「深色」。悬停在目标图标上可查看用法，完整选号规则见「OMP 设置」。
- **导入文件**：「＋ 添加 → 从文件导入…」预览 Cockpit 文件，勾选后确认。Hermes 只导入订阅登录；其他目标先更新本地账号库。Codex 和 Pi 只有一个当前登录，同时导入多个登录时只存入管理器。
- **切号或写入 API**：Codex、OpenCode、Pi 的订阅行可点「切换」，当前账号也可重新切换。Codex、OpenCode、Pi、OMP 的 API 行可点「写入」；高亮表示目标已存有该供应商，点击可重新同步。Codex 可保存多个供应商，但写入会切换当前供应商；检测到桌面版或服务时，可选择随切换启动或重启，也可只切换 CLI 或取消。
  - **Codex**：把账号写进 `$CODEX_HOME/auth.json`（默认 `~/.codex/auth.json`，设置里可改目录；Codex CLI 与桌面版共用这个文件，已打开的桌面版需重启才生效）。写之前先加密备份、原子替换并保持 0600、保留文件里其它键；目录不存在（不会创建）、凭据存在系统密钥环、文件只读 / 格式不认识 / 是 API Key 登录时，切号失败并说明原因，什么都不改。
  - **OpenCode**：通过 OpenCode 的命令行（`opencode api …`）把账号设为 OpenCode 里 `openai` 的当前 OAuth 凭据：OpenCode 里已有同一账号的凭据就复用（账号库的令牌更新时先换成新令牌）再激活，没有就新建并激活。需要已安装 OpenCode；找不到命令行时切号失败并提示，设置里的“OpenCode 命令路径”可手动指定（留空自动检测）。
  - **OpenCode 速度选项（Fast）**：同步 API 时，如果装的 OpenCode 不低于 2.0，本工具会在 `opencode.json` 的 `providers.openai`（ChatGPT 订阅登录用的内置提供商）里，给 GPT-6.2 Astra / Sol、GPT-6.1 Sol / Terra、GPT-6 Astra / Luna 各加 `low-fast`、`medium-fast`、`high-fast`、`xhigh-fast`、`max-fast` 五个变体：设置照抄 OpenCode 自己的同强度变体，再加 `service_tier: "priority"`（Codex 的 Fast 用的就是它）。这样不依赖 OpenCode 能否下载 models.dev 目录。已有的同名变体不会被改。OpenCode 不低于 2.4.1 时还会打开 `experimental.model_speeds`（OpenCode 自带的速度选项，要能下载 models.dev 才有内容）；你自己设过的值（包括 `false`）不会被改。写前照常备份。
  - **API 的 Fast 同步给 OpenCode**：对启用 Fast 的官方 OpenAI Responses API，在支持的模型上写入 `<档位>-fast` 或 `fast` 变体，附加 `service_tier: "priority"`，不改变模型 ID。取消勾选 Fast 后，下次导入该 API 会移除这些变体。Fast 按官方更高单价计费。
  - **OMP 账号池**：点「加入」，或在「⋯」里移出；这不会删除管理器里的账号。新加入且没有单独规则的账号默认保留 10%、回切 90%。拖动把手或用「上移 / 下移」调整优先级，点规则设置保留和回切阈值。更改只在「写入 OMP」后生效。已导入的自定义 API 以 `dsh-managed-` 前缀出现在模型列表中。
  - **Pi**：把账号写进 pi 的 `auth.json`（`PI_CODING_AGENT_DIR` 指定的目录，默认 `~/.pi/agent`，Windows 为 `%USERPROFILE%\.pi\agent`）里的 `openai-codex`，也就是 pi `/login` 里“OpenAI (ChatGPT Plus/Pro)”那种登录，和 Codex CLI 用同一种令牌。文件里其它内容（别的供应商、API Key）原样保留；写前加 pi 自己的文件锁（`auth.json.lock`）、先做加密备份，写后回读核对。正在运行的 pi 会自动读取新登录，无需重启。没装 pi（没有它的目录）时切号失败并提示，不会替你创建目录。
  - **API 同步给 pi**：仅勾选导入的 API 写进 pi 的 `models.json`（自定义供应商：地址、协议 `openai-responses` / `openai-completions`、模型列表），Key 以 `api_key` 存进 pi 的 `auth.json`，不明文写进 `models.json`。推理档位按模型实际支持的写成 pi 的 `thinkingLevelMap`；上下文和最大输出沿用这里记录的值，官方 OpenAI GPT-6 和 DeepSeek 缺省时按官方上限补上。只增删本工具写过的供应商和 Key，你在 pi 里自己加的不动；未勾选的供应商保持不变。写前备份，`auth.json` 照样加 pi 的锁。没装 pi 时跳过。在 pi 里用 `/model` 选用（看名字里的“API · 供应商名”）。Fast 暂不同步给 pi。
  - **Hermes**：可从已有账号或同一个 Cockpit JSON 批量导入多个 Codex 登录。直接追加到指定 Hermes `auth.json` 的账号池，不改原 JSON、本地账号库、已有 Hermes 账号或轮换顺序，也无需重新登录。访问令牌过期时，会提示交给 Hermes 尝试续期。设置可指定 Hermes 主目录或档案目录；先在预览核对路径。如该档案继承主目录的登录，请选择主目录导入，避免遮蔽原有账号。使用原生 ChatGPT/Codex 订阅模式；同一份登录不要同时交给 Hermes 和其他客户端续期。
  - **Hermes 主表设置**：「尝试顺序」从主力到备用，可直接选模型、拖动调序、设为主力或移出备用。「可选供应商」始终保留；同一 API 或外部供应商可分别加入多个不同模型。Codex 订阅池只占一项，账号和策略在下方独立管理；仅「按优先顺序」时可调整池内顺序。切到其他目标再切回同一档案，未写入的改动仍在。点「写入 Hermes」一起保存；API 行的「只写入 Hermes，不设备用」不会启用备用。使用付费备用可能产生费用。
  - **Hermes 的 ChatGPT / Codex 模型列表**：使用 Hermes 自己的登录和模型发现功能，不需要安装 Codex CLI 或 OMP。查询失败、超时或版本不支持时，依次读取当前档案的 `provider_models_cache.json` 中的 `openai-codex` 列表、管理器为该档案保存的上次成功列表和内置列表。日志显示本次来源。保留已配置的模型；离线列表不表示当前账号一定有权限。只查目录，不续期、不发送对话。
  - **API 统一标记**：供应商和模型显示名含「API」，便于区分订阅和 API，不改供应商编号、Key、地址或模型 ID。
  - **共用账号的风险**：同一个 refresh token 被多个客户端同时用，一个客户端刷新后，其他客户端可能收到 `refresh_token_reused`。手动切换到另一个受支持的客户端正在使用的账号时会提示。
  - 切号前会吸收受支持客户端中较新的令牌。账号列表的「当前」标记随目标变化；OMP 由自己调度，不显示单一当前账号。
- **管理 API 供应商**：从「＋ 添加」新增供应商，点行内编辑按钮修改名称、地址、模型、协议和密钥。
  - **模板**：添加 / 编辑窗口的“供应商名称”可选 OpenAI、DeepSeek、火山 Coding Plan、火山 Agent Plan、阿里 Token Plan，也可自定义。选中模板只填空着的 URL 和模型，协议只在 URL 被填入时跟着模板走，API Key 不动。
  - **阿里 Token Plan**：个人版（含 Essential）选择此模板，填入百炼个人版专属 Key。默认使用北京区套餐地址和 Responses 协议，`auto` 自动选模。选模板和点击「查询官方模型」均匿名读取[个人版官方名单](https://help.aliyun.com/zh/model-studio/token-plan-personal-overview)，只列对话模型，不验证密钥；读取失败时保留内置或已填列表。不适用于旧 Coding Plan 或按量付费 Key。
  - **查询官方模型**：按当前 Key 从 OpenAI 或火山方舟北京区的 `<baseURL>/models` 查询模型；套餐之间不混用列表。保存前可删去不需要的 ID。
  查询 OpenAI 的推荐模型时，实时读取官方选型指南并与 Key 的可见 ID 取交集；指南不可读或无匹配时按可见的通用 GPT 版本及各系列最新版筛选。取消“仅推荐模型”可查询全部。Coding Plan 遇到 404、405 或空列表时，匿名读取官方[支持的模型](https://ark.volcengine.com/region:cn-beijing/docs/coding-plan-personal-plan-overview#supported-models)表，标明文档来源，不视为账号权限证明。
  - **思考程度**：Responses 协议下，火山方舟 Coding / Agent Plan 按方舟文档给支持的模型配置档位；OpenAI 官方 API（`https://api.openai.com/v1`）的 GPT-6 系列（`gpt-6`、`gpt-6.1-sol` 等）配置 low / medium / high / xhigh / max。只补没有档位的模型，已有的不覆盖。
  - **上下文与输出上限**：OpenAI 官方 API 的 GPT-6 系列按官方上限填入最大输入 922000、最大输出 128000，以及文字和图片输入。只补缺的项，已有设置不改。超过 272K token 时 OpenAI 按长上下文价计费。
  - **DeepSeek 官方 API**（模板“DeepSeek”，`https://api.deepseek.com`，Chat Completions）：`deepseek-flash`（V4.1-Flash，支持图片）和 `deepseek-v4-pro`（仅文字）写入思考程度 low / high / max、`contextWindow` 1000000、`maxTokens` 384000；只补缺的项。
  - **OpenAI Fast**：官方 OpenAI 地址 + Responses 协议时可勾选 Fast，导入 OpenCode 时写入优先处理变体。
- **查询额度**：「刷新全部」查询所有订阅账号；有勾选项时仅查勾选的账号。显示 5 小时与本周的剩余额度和北京时间重置点；自动刷新按设置的固定间隔运行，不会替你切号。
- **导入 / 导出 Cockpit 格式 JSON**：支持 Codex 与 API Key 账号。文件写入本地前先做加密备份；
  导出是**明文** JSON，默认不覆盖已有文件。本地导出和 WebDAV 上传都使用 `aimg_yyyy-MM-dd_HH-mm-ss.json`。
  **WebDAV 同步**（设置里填地址和应用密码，手动上传 / 下载）：云端目录是 `/AccountManager/`，这个目录是中立的，写同样 Cockpit 格式 JSON 的工具可以共用；
  上传总是写进 `/AccountManager/`；下载取该目录里**最新的一个 `.json`**，不限制前缀。旧的 `dsh_*.json` 仍可下载或手动导入，不用改名。
  下载的文件一律先进入导入预览，勾选并“确认导入”后才会写入本机。只有 `/AccountManager/` 不存在或里面没有 `.json` 时，才会去看旧版本用的目录 `/DshAccountManager/`
  并取其中最新的文件（确认框和状态栏会写明实际用的是哪个目录）；旧目录只读取，不会写入、删除或创建。
- **撤销删除供应商**：从删除前的加密备份恢复到本地，不写入客户端。
- **加密账号库与备份**：账号保存在加密文件里（Windows 用 DPAPI，Linux 用 AES-GCM + 0600 密钥文件）；每次写入前都先做加密备份。
- **其他**：添加账号（OpenAI OAuth 浏览器授权 / 添加 API）、托盘常驻、多选、已脱敏的运行日志、程序内升级。

## 从旧版升级

以前保存在 dsh 档案中的 API 供应商和密钥会一次性复制到管理器本地。已存在的加密账号库继续使用。不会改动或删除 dsh、Cindy 或已导出的文件。

## 下载与安装

在 [Releases](https://github.com/ruoshuixx/dsh-account-manager/releases/latest) 下载，每个文件旁边都有同名的 `.sha256` 校验文件：

| 平台 | 文件 |
|---|---|
| Windows x64 | `AIAccountManager-<版本>-win-x64.exe`（单文件，自带 .NET 运行时，放在可写目录里双击运行） |
| Ubuntu / Debian amd64 | `AIAccountManager-<版本>-amd64.deb` |

从 v0.2.1 起使用上述文件名，`<版本>` 为去掉 `v` 的标签；Release 同时保留旧名称的兼容副本，供旧版本更新。

校验：`sha256sum -c AIAccountManager-<版本>-amd64.deb.sha256`（在文件所在目录执行）。

Ubuntu：

```bash
sudo apt install ./AIAccountManager-<版本>-amd64.deb        # 安装；之后在“应用程序”列表里能找到，也可以命令行运行 dsh-account-manager
sudo apt remove dsh-account-manager                          # 卸载
```

程序装在 `/opt/dsh-account-manager`。卸载不会删除你的账号库、设置和备份（见下面的数据位置），需要的话自己删。

### 程序内升级

启动时会检查更新；有新版时显示提示和升级横幅，没有新版或检查失败时不会打扰你。也可在设置或托盘中点「检查更新」。确认升级后下载对应资产、校验 SHA-256，然后：

- Windows：替换自身并重启。
- Ubuntu（.deb 安装）：下载完成后退出，弹出系统的管理员授权窗口（polkit），自动安装新 .deb 并启动新版；授权被取消或安装失败时仍启动旧版，并在下次启动时提示原因。

检查更新只访问公开的 GitHub Release，不需要 GitHub 账号或令牌；预发布版本不会被当作更新。

## 数据放在哪里

安装包、程序和数据目录的历史名称保持不变：

| 内容 | 位置 |
|---|---|
| 本地 API 供应商与密钥 | 账号库同目录的 `providers/` |
| Codex 当前账号（切换目标选 Codex 时） | `$CODEX_HOME/auth.json`（默认 `~/.codex/auth.json`）的 `tokens` 与 `last_refresh`，其它键不动 |
| OpenCode 当前账号（切换目标选 OpenCode 时） | 不直接读写文件，通过 OpenCode 命令行 `opencode api …` 操作它的 `openai` 凭据 |
| 全部 Codex 账号（多账号） | 加密账号库：Linux `~/.config/DshAccountManager/accounts.vault`，Windows `%LOCALAPPDATA%\DshAccountManager\accounts.vault` |
| 导入的 Cockpit 原始字段缓存 | 账号库同目录的 `account-manager-state.json`（敏感字段已密封） |
| 加密备份 | Linux `~/.local/share/DshAccountManager/Backups`，Windows `%LOCALAPPDATA%\DshAccountManager\Backups` |
| 设置和日志 | Linux `~/.config/DshAccountManager/`、Windows `%LOCALAPPDATA%\DshAccountManager\`；日志在其中的 `logs/`，超过 10 天的自动清除。0.2.2 及以前放在程序所在目录（如桌面），首次启动 0.2.3 时会自动迁移过来并清除原文件 |

旧版 dsh 后端的文件格式和互操作设计见 [docs/ARCHITECTURE-DSH.md](docs/ARCHITECTURE-DSH.md)。

## 安全边界

- 本地新增、删除、编辑或导入前先做加密备份。
- 令牌和 Key 不会出现在界面、日志或错误信息里；导出的 JSON 是明文，仅在你明确选择导出时生成。
- 切号只写所选客户端，不会主动向 OpenAI 刷新令牌。Codex 桌面版的重启提示会明确提示正在运行的任务可能受影响。

## 添加 Codex 账号（浏览器授权）

1. 「＋ 添加」→「登录订阅账号」→「在浏览器中打开」，在 OpenAI 官方页面登录并授权。
2. 正常情况下自动接收本机回调；没有自动完成时，粘贴浏览器地址栏里完整的 `http://localhost:端口/auth/callback?code=...&state=...` 地址，点击「完成授权」。
3. 核对显示的邮箱和工作区，点击「保存账号」。已存在的账号需要确认后才会更新。

授权使用 PKCE 与随机 state，只监听 `127.0.0.1`（优先 1455，被占用时用 1457），10 分钟超时；关闭窗口或切到 API 选项卡会取消授权并释放端口。
添加账号不会把它设为客户端的当前账号；需要切换时请在主界面操作。

## 从源码构建

需要 .NET 8 SDK。

```bash
dotnet run --project src/AccountManager.App                  # 开发运行
dotnet test AccountManager.sln -c Release                    # 测试
```

Windows 单文件 exe（也可以在 Linux 上交叉编译）：

```bash
dotnet publish src/AccountManager.App/AccountManager.App.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist/win-x64
```

Ubuntu .deb：

```bash
scripts/Publish-Linux.sh <版本> /tmp/dam-publish
scripts/Build-Deb.sh /tmp/dam-publish /tmp/dam-deb <版本>    # 产出 AIAccountManager-<版本>-amd64.deb、旧名称兼容副本及各自的 .sha256
```

发布流程见 [docs/RELEASING.md](docs/RELEASING.md)。

## 项目结构

```
src/AccountManager.Core/     业务核心（无 UI 依赖）
  Dsh/                       本地文件格式、旧版数据兼容、账号库
  Accounts/ Quota/ Actions/  账号映射与切换、额度、添加 / 删除 / 编辑
  Import/ Export/ Sync/      Cockpit 格式 JSON 导入导出、WebDAV
  Security/ Updates/         加密与备份、程序内升级
src/AccountManager.App/      Avalonia 界面（MVVM）
tests/                       单元测试与旧版数据格式的互操作测试
```

测试全部使用临时的 `DSH_HOME` 和应用数据目录，不会触碰真实的 `~/.dsh`。

## 其他说明

- 界面只有一套 XAML，两个平台共用。Linux 使用已安装的系统字体（优先黑体 / 微软雅黑 / Noto Sans CJK SC / 文泉驿），可用环境变量 `DAM_UI_FONT` 指定字体族。
- 默认和设计最小尺寸均为 860×480。界面跟随系统缩放；可用区域不足时整体按比例缩小，需要固定倍数时可设置 `AVALONIA_GLOBAL_SCALE_FACTOR`。
- OAuth 授权和额度查询沿用系统的代理设置（Windows 系统代理、Linux 的 `http_proxy` 等环境变量）。

## 许可证

[MIT](LICENSE)
