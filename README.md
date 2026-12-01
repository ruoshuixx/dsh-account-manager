# AI 账号管理（AI Account Manager，原 DSH 账号管理）

给 **dsh、Codex、OpenCode、Pi 和 Oh My Pi（OMP）** 用的桌面小工具：向所选客户端导入 ChatGPT（Codex）登录和自定义 API、查看目标配置、查询额度和导入导出账号文件。
**同一套 C# / Avalonia 代码，在 Windows 与 Ubuntu 桌面上运行**，界面完全一致。

- 技术栈：.NET 8 + Avalonia 11。
- 许可证：[MIT](LICENSE)。
- 下载：[GitHub Releases](https://github.com/ruoshuixx/dsh-account-manager/releases/latest)（Windows 单文件 exe；Ubuntu / Debian 的 .deb 安装包）。仓库名、程序文件名、安装包名、数据目录都没有变，旧版本可以直接在程序里升级。

> **声明**：这是个人开发的非官方工具，与 DeepSeek、OpenAI、OpenCode 没有任何关联。它只改它自己负责的那一小部分 dsh 配置；
> 第三方插件（例如 `dsh-subscriptions`）的数据一律不读不写。账号令牌和 API Key 是敏感信息，请自行妥善保管导出的文件。

## 它能做什么

- **读取目标配置**：选好目标后点「读取」，主窗口直接显示该客户端配置里的 Codex 登录和 API 供应商，与下方的管理器本地列表区分；无需确认，也不会触发导入。
- **导入**：先选 Codex、dsh、OpenCode、Pi 或 OMP，再选「导入 → 从已有配置导入」或「选择文件」。预览中独立勾选账号和 API 后确认。文件来源先更新本地配置，只向目标发送本地成功处理的条目；读取与切换目标不推送。OMP / OpenCode 可多选账号；其他目标只有一个当前登录，从文件导入多个登录时只存入管理器，不选定其中一个。Codex 仅支持 Responses API。
- **把 Codex 账号切给 Codex / dsh / OpenCode / Pi / OMP 之一**：本工具把你所有的 Codex 账号保存在自己的加密账号库里。工具栏“删除”按钮旁有五个单选框 **Codex / dsh / OpenCode / Pi / OMP**（圆点在上、名字在下），**永远只选一个**（点已选的那个还是选着；这是“切换目标”，设置会记住，首次默认 Codex）。
  切号（手动点「切号」、自动切号、导入或添加时需要把账号设为当前）**只写你选中的那一个程序**，其它几个一个字节都不动：
  - **dsh**：把目标账号写成 dsh 当前的 Codex 凭据（dsh 运行中会热加载，不用重启）。不再顺带写 Codex 的 `auth.json`。
  - **Codex**：把账号写进 `$CODEX_HOME/auth.json`（默认 `~/.codex/auth.json`，设置里可改目录；Codex CLI 与桌面版共用这个文件，已打开的桌面版需重启才生效）。写之前先加密备份、原子替换并保持 0600、保留文件里其它键；目录不存在（不会创建）、凭据存在系统密钥环、文件只读 / 格式不认识 / 是 API Key 登录时，切号失败并说明原因，什么都不改。
  - **OpenCode**：通过 OpenCode 的命令行（`opencode api …`）把账号设为 OpenCode 里 `openai` 的当前 OAuth 凭据：OpenCode 里已有同一账号的凭据就复用（账号库的令牌更新时先换成新令牌）再激活，没有就新建并激活。需要已安装 OpenCode；找不到命令行时切号失败并提示，设置里的“OpenCode 命令路径”可手动指定（留空自动检测）。
  - **OpenCode 速度选项（Fast）**：同步 API 时，如果装的 OpenCode 不低于 2.0，本工具会在 `opencode.json` 的 `providers.openai`（ChatGPT 订阅登录用的内置提供商）里，给 GPT-6.2 Astra / Sol、GPT-6.1 Sol / Terra、GPT-6 Astra / Luna 各加 `low-fast`、`medium-fast`、`high-fast`、`xhigh-fast`、`max-fast` 五个变体：设置照抄 OpenCode 自己的同强度变体，再加 `service_tier: "priority"`（Codex 的 Fast 用的就是它）。这样不依赖 OpenCode 能否下载 models.dev 目录。已有的同名变体不会被改。OpenCode 不低于 2.4.1 时还会打开 `experimental.model_speeds`（OpenCode 自带的速度选项，要能下载 models.dev 才有内容）；你自己设过的值（包括 `false`）不会被改。写前照常备份。
  - **API 的 Fast 同步给 OpenCode**：dsh 里勾了“Fast”的 API（官方 OpenAI 地址、Responses 协议），同步到 OpenCode 时，对有 Fast 孪生模型的模型，在它的变体里加 `<档位>-fast`：照抄该档位的请求体（`reasoning.effort`），再加 `service_tier: "priority"`；没有档位的模型加一个 `fast` 变体。孪生模型本身不共享（OpenCode 没有 dsh 的 Fast 插件）。取消勾选后，下次同步这些变体就没了。Fast 按官方更高单价计费。
  - **Oh My Pi (OMP)**：Windows 和 Linux 均支持本地 OMP 19.3。先运行一次 OMP；导入时只合并勾选的 Codex 登录，保留 OMP 原有账号和较新令牌；不显示单一当前账号或切号按钮，由 OMP 自行调度。自定义 API 以 `dsh-managed-` 前缀出现在模型列表；模型定义在 `models.yml`，Key 由 OMP 凭据库保存。
  - **Pi**：把账号写进 pi 的 `auth.json`（`PI_CODING_AGENT_DIR` 指定的目录，默认 `~/.pi/agent`，Windows 为 `%USERPROFILE%\.pi\agent`）里的 `openai-codex`，也就是 pi `/login` 里“OpenAI (ChatGPT Plus/Pro)”那种登录，和 Codex CLI 用同一种令牌。文件里其它内容（别的供应商、API Key）原样保留；写前加 pi 自己的文件锁（`auth.json.lock`）、先做加密备份，写后回读核对。正在运行的 pi 会自动读取新登录，无需重启。没装 pi（没有它的目录）时切号失败并提示，不会替你创建目录。
  - **API 同步给 pi**：仅勾选导入的 API 写进 pi 的 `models.json`（自定义供应商：地址、协议 `openai-responses` / `openai-completions`、模型列表），Key 以 `api_key` 存进 pi 的 `auth.json`，不明文写进 `models.json`。推理档位按模型实际支持的写成 pi 的 `thinkingLevelMap`；上下文和最大输出沿用这里记录的值，官方 OpenAI GPT-6 和 DeepSeek 缺省时按官方上限补上。只增删本工具写过的供应商和 Key，你在 pi 里自己加的不动；未勾选的供应商保持不变。写前备份，`auth.json` 照样加 pi 的锁。没装 pi 时跳过。在 pi 里用 `/model` 选用（看名字里的“API · 供应商名”）。Fast 暂不同步给 pi。
  - **API 统一标记**：同一个模型名（如 gpt-6.2-astra）既可能走 ChatGPT 订阅、也可能走 API，所以本工具给所有 API 统一加标记：供应商显示名加“（API）”（如 `OpenAI1（API）`），每个模型显示名写成 `gpt-6.2-astra · API · OpenAI1`（Fast 模型末尾仍是 ` (Fast)`）。dsh 自己的配置、命令行档案、OpenCode、pi、Codex 都用同一套名字；不带 API 字样的就是订阅。只改显示名，供应商编号、Key、地址、模型都不变；名字里本来就有 API 的不重复加；改了供应商名，模型标记跟着更新；导出给 Cockpit 时去掉“（API）”。旧版留下的 `-fast` / `-fast-fast` 别名只在 dsh 里有效，不再同步给 OpenCode、pi、Codex。
  - **为什么只能选一个**：同一个 refresh token 被多个程序同时用，其中一个刷新后，别的程序再用就会报 `refresh_token_reused`。所以切号前如果该账号正是另一个程序（目标之外的 dsh / Codex / OpenCode）当前在用的账号，手动切号会先弹确认说明风险；自动切号直接跳过这类账号。
  - 切号前，先把 dsh、Codex 的 `auth.json`、OpenCode、pi 里同一账号**较新**的令牌写回账号库（用 Codex 自己登录、账号库里还没有的账号也会先收进账号库），保证账号库里永远是最新的 refresh token。
  - 账号列表的“当前”标记跟着所选目标走（dsh 看它的授权、Codex 看 `auth.json`、OpenCode 看当前的 openai 凭据）。状态栏会写明切的是哪个：“已切换 OpenCode 账号：…”。
  - 这一版里 API 供应商仍是 dsh 的（目标选 Codex / OpenCode 时工具栏会提示）。
  - 切号前，如果 dsh 已经刷新了当前账号的令牌，会先把**较新**的令牌写回账号库，绝不用旧令牌覆盖新令牌。
  - dsh 里原本登录的、账号库里还没有的账号，会被自动收进账号库并显示为当前账号。
  - 在一个还没有 Codex 路由的档案里切号时，会顺带启用内置的 `openai-codex` 路由并写入官方现行 Codex 模型（`gpt-6.1-sol`、`gpt-6-astra`、`gpt-6-luna`，只写 id；已有的条目不动；只有“完全是空的”条目（0.1.2 写入的 `openai-codex: {}`，没有任何用户选择）会在导入或切号时补全成这份列表，补全前先做加密备份；只要条目里有任何一个键就保持原样）。
- **管理 API 供应商**：读写档案里的 `cordis.patch.yml`（`llm-pi-ai` 的 `config.providers`）和凭据文件里的 Key 引用，
  支持新增、编辑（名称 / 地址 / 模型 / Chat Completions 或 Responses 协议 / 换 Key）、删除。只替换被修改的那个供应商的文本。
  - **模板**：添加 / 编辑窗口的“供应商名称”是可编辑下拉框，内置 OpenAI、火山 Coding Plan、火山 Agent Plan 三个模板；选中模板时只填空着的 URL 和模型（已填的不动），协议只在 URL 被填入时跟着模板走，API Key 不动；仍可输入自定义名称。
  - **查询官方模型**：添加 / 编辑 API 时可点查询，按当前 Key 从 OpenAI 或火山方舟北京区的 `<baseURL>/models` 填入最新 ID。套餐之间不混用列表。可先删去不需要的 ID，保存后按现有规则共享给 Codex（Responses 供应商）。DSH 的 Fast 别名不会再次生成 `-fast-fast`，由本工具生成的别名不随 Cockpit 模型清单导出。OpenAI 的离线模板也包含 `gpt-6.2-astra` 和 `gpt-6.2-sol`。
  查询 OpenAI 的推荐模型时，实时读取官方选型指南并与 Key 的可见 ID 取交集；指南不可读或无匹配时按可见的通用 GPT 版本及各系列最新版筛选。取消“仅推荐模型”可查询全部。Coding Plan 遇到 404、405 或空列表时，匿名读取官方[支持的模型](https://ark.volcengine.com/region:cn-beijing/docs/coding-plan-personal-plan-overview#supported-models)表，标明文档来源，不视为账号权限证明。
  - **思考程度**：Responses 协议下，火山方舟 Coding / Agent Plan 按方舟文档给支持的模型配置档位；OpenAI 官方 API（`https://api.openai.com/v1`）的 GPT-6 系列（`gpt-6`、`gpt-6.1-sol` 等）配置 low / medium / high / xhigh / max。只补没有档位的模型，已有的不覆盖。
  - **上下文与输出上限**：OpenAI 官方 API 的 GPT-6 系列写入官方上限：`contextWindow` 922000（官方最大输入；总窗口 1,050,000）、`maxTokens` 128000、`input` 文字和图片。dsh 对没有内置资料的供应商默认只有 262144 / 32768 / 仅文字。只补缺的项，你设过的值不改。单次输入超过 272K token 时 OpenAI 按长上下文价计费（输入 2 倍、输出 1.5 倍）。
  - **DeepSeek 官方 API**（模板“DeepSeek”，`https://api.deepseek.com`，Chat Completions）：`deepseek-flash`（V4.1-Flash，支持图片）和 `deepseek-v4-pro`（仅文字）写入思考程度 low / high / max、`contextWindow` 1000000、`maxTokens` 384000；只补缺的项。
  - **OpenAI Fast**：官方 OpenAI 地址 + Responses 协议时，窗口里出现“附带 Fast 模型（优先处理，按更高单价计费）”勾选（新建默认勾选）。勾选后为每个 GPT-6 系列模型写一个 `<id>-fast`（名字“… (Fast)”，档位同基础模型，不在模型框里显示）；它们由下面的 Fast 组件（0.2.0）以基础模型 + `service_tier: "priority"` 发出。保存时自动安装 / 更新组件，首次安装或更新后需要完全退出 DSH 再打开；装不上组件时不写 Fast 模型，其余照常保存并提示。
- **查询额度**：只读 `GET https://chatgpt.com/backend-api/wham/usage`，显示 5 小时与本周期剩余；可设置自动刷新，也可开启“额度快用完时自动切号”。
- **导入 / 导出 Cockpit 格式 JSON**：解析 Cockpit 导出的账号数组（Codex 账号与 API Key 账号），导入前先做加密备份，导入不会切换当前账号；
  导出是**明文** JSON，默认不覆盖已有文件，文件名 `dsh_yyyy-MM-dd_HH-mm-ss.json`；也可以通过 WebDAV 上传 / 下载。
  **WebDAV 同步**（设置里填地址和应用密码，手动上传 / 下载）：云端目录是 `/AccountManager/`，这个目录是中立的，写同样 Cockpit 格式 JSON 的工具可以共用；
  文件名前缀（`dsh_…`）用来区分是谁上传的。上传总是写进 `/AccountManager/`；下载时取该目录里**最新的一个 `.json`**（不看前缀，这就是共享），
  下载的文件一律先进入导入预览，勾选并“确认导入”后才会写入本机。只有 `/AccountManager/` 不存在或里面没有 `.json` 时，才会去看旧版本用的目录 `/DshAccountManager/`
  并取其中最新的文件（确认框和状态栏会写明实际用的是哪个目录）；旧目录只读取，不会写入、删除或创建。
- **引用保护与修复**：dsh 的设置里有些地方按“供应商 + 模型”点名路由（默认模型、子代理可用模型等）。
  删除供应商或去掉它的模型前，本工具会列出仍在引用它的设置，让你选择“改用其他供应商 / 模型”或“连同引用一起删除（仅列表项）”；
  删除后状态栏有“撤销”（从删除前的加密备份恢复，原 ID、Key 引用和 Key 都在）。每次读取账号后还会自检，发现失效引用时状态栏出现“修复”入口。
  导入 API 账号时，按接口地址 + Key 匹配 dsh 里已有的供应商并更新它，不会再新建重复的供应商。
- **让主代理能把任务委派给你的模型**：dsh 只允许子代理使用 `subagent-model-selection-settings`（`cordis.patch.yml`）里 `enabled: true` 且列在 `allowedModels` 里的“供应商 + 模型”。
  每次**导入**成功后，以及切号时**首次启用内置 Codex 路由**时，本工具都会把候选路由合并进这一项：你档案里每个供应商列出的模型；Codex 则是你在 `openai-codex` 下明确列出的模型（本工具启用路由时写入的就是官方现行列表），
  没有列出时用官方当前的 `gpt-6.1-sol`、`gpt-6-astra`、`gpt-6-luna`（能找到 dsh 自带的模型目录时，只保留目录里有的；不会加入 gpt-6-sol、gpt-5.6 系列或已下线的 gpt-5.5 / gpt-5.3-codex-spark）。
  你自己加的条目不会被改动或删除，也不会写入重复项；写入前先加密备份并在锁内回读校验。结果只出现在导入结果和运行日志里。
  **改动只对 dsh 里的新对话生效**：请在 dsh 中新建对话后，再让主代理调用子代理。
- **Codex 模型跟着账号走**：每次**导入**成功后（以及首次启用 Codex 路由时），本工具用当前 dsh 账号的访问令牌向 OpenAI 询问这个账号能用哪些 Codex 模型（一次只读 `GET https://chatgpt.com/backend-api/codex/models`，和 Codex 自己的请求一样；令牌必须还有 10 分钟以上有效期，否则用账号库里另一个未过期账号的令牌，**绝不刷新令牌**；没有可用令牌就跳过并说明）。
  选择规则（你定的）：OpenAI 标为可见（`visibility: list`）、接受文本输入的模型全部采用，**排除旧模型 `gpt-6-sol` 和所有 `gpt-5*`**，按 OpenAI 给的优先级排序；每个支持 Fast 的模型再配一个“(Fast)”孪生（见下一条）。今天的结果是 `gpt-6.1-sol`、`gpt-6.1-terra`、`gpt-6-astra`、`gpt-6-luna`，各带 Fast。
  路由里缺的模型会追加进 `openai-codex` 的 `models` 列表：dsh 自带目录里有的写成只有 id；目录里没有的（例如新模型 `gpt-6.1-terra`）带上名字、上下文长度、输入类型和推理档位（OpenAI 没给最大输出，按 128000；dsh 不认识的档位如 `ultra` 会丢掉）。
  本工具记住自己写过哪些模型（`codex-models-state.json`；0.1.3 / 0.1.4 写的也算）。账号不再提供、或落入排除规则的，会连同孪生一起移除——但仍被默认模型等设置引用的不移除（只在结果和日志里说明）；你自己写的条目永远不动。取不到清单时（没有令牌、断网、接口变了）现有模型原样保留；新建的路由先用内置清单（上面四个）。导入结果里有一行“已从 OpenAI 获取账号可用模型：…；新增 …；移除 …”，或“未能获取账号模型清单（原因），保持现有模型不变”。不会改默认模型；子代理候选是这些基础模型（不含 Fast）。
  **上下文长度**：本工具管理的 Codex 模型（基础模型和它们的 Fast 孪生）的 `contextWindow` 设为账号清单里的 `max_context_window`（今天是 872000，约 100 万减去 128000 的输出预留；OpenAI 后端对超过约 92 万的输入会拒绝，所以永远不会写更大的值，更不会写 1000000），取不到该字段时用清单的 `context_window`。只有本工具写的条目会被改：只有 id 的条目加一行 `contextWindow`（其余仍由 dsh 目录补全），显式条目（如 terra）和 Fast 孪生就地改数字；你自己写的条目和你设的 `contextWindow` 不动；取不到清单时保持原值（新建的路由用内置的 872000）。导入结果会写明改了哪些。**上下文越长，每条消息消耗的订阅额度越多。**
- **Fast 模式（Codex 订阅与 OpenAI 官方 API，不需要任何第三方插件）**：dsh 本身没有“服务档位”设置，所以本工具自带一个只有几十行的小插件 `dsh-account-manager-fast`（MIT，源码在 `plugins/dsh-account-manager-fast/`，已打包进程序）。
  每次**导入**成功后（以及切号时首次启用 Codex 路由时），如果 `openai-codex` 路由里有 `gpt-6.1-sol`、`gpt-6-astra`、`gpt-6-luna`，本工具会：① 把这个插件装进 dsh 档案（`<DSH_HOME>/profiles/<档案>/node_modules/dsh-account-manager-fast/`，并把它的名字追加到档案 `package.json` 的 `dsh.profile.bundles`；不需要 dsh 命令行、pnpm 或联网，写之前先加密备份 `package.json`，其余字节一个不动）；② 在路由里补上 `gpt-6.1-sol-fast`、`gpt-6-astra-fast`、`gpt-6-luna-fast`（名字是“… (Fast)”，上下文、输出上限、输入类型和推理档位照搬基础模型）。
  选这些 `-fast` 模型时，请求会以基础模型发出并带上 `service_tier: "priority"`（Codex 的 Fast 模式）；其他请求不受影响。不会改默认模型，也不会把 `-fast` 模型交给子代理候选。
  **首次安装（或更新组件）后需要完全退出 DSH 再打开**，Fast 模型才可用（dsh 只在启动时读取插件列表）。**Codex 的 Fast 按官方规则以 2.5 倍消耗订阅额度；官方 API 的 Fast 是 OpenAI 的优先处理，按更高单价计费。** 组件 0.2.0 起除 `openai-codex` 路由外，也处理走 `https://api.openai.com`（Responses 协议）且同一供应商里列有基础模型的 `-fast` 模型。
  只在组件装好并列在档案里时才会有 `-fast` 模型；组件缺失或装不上时，本工具会把它自己写入的 `-fast` 模型再移除（避免把 `-fast` 模型名原样发给 OpenAI），你自己写的条目不动。档案还没有 `package.json`（dsh 从没启动过）或它的格式不认识时会拒绝安装并说明原因。
  手动移除：删除 `<DSH_HOME>/profiles/<档案>/node_modules/dsh-account-manager-fast/` 文件夹，从 `package.json` 的 `dsh.profile.bundles` 里去掉 `"dsh-account-manager-fast"`，再删掉路由里的 `*-fast` 模型，重启 dsh。
- **加密账号库与备份**：账号保存在加密文件里（Windows 用 DPAPI，Linux 用 AES-GCM + 0600 密钥文件）；每次写入前都先做加密备份。
- **其他**：添加账号（OpenAI OAuth 浏览器授权 / 添加 API）、托盘常驻、多选、已脱敏的运行日志、程序内升级。

## 平台与目标客户端

| 平台 | dsh 客户端 | DSH 主目录 | 配置档案 |
|---|---|---|---|
| Windows | 官方 DeepSeek Harness 桌面版 | `%USERPROFILE%\.dsh`（或环境变量 `DSH_HOME`） | `profiles/desktop` |
| Ubuntu | dsh-tauri | `~/.dsh`（或环境变量 `DSH_HOME`） | `profiles/tauri` |
| Windows / Ubuntu | dsh 命令行（`dsh --profile cli`、`deepseek`） | 同上 | `profiles/cli` |

配置档案自动检测：依次取 `desktop`，`tauri`，再取 `profiles/` 下按名称排序的第一个其它目录；也可以在「设置」里手动指定 **DSH 主目录** 和 **配置档案**（留空 = 自动）。
凭据文件是所有档案共用的，切号对桌面版和命令行同时生效。每次读取后，本工具管理的档案里的供应商（Codex 路由和 API）会同步到其它已初始化的客户端档案（如 `cli`）：只覆盖同名供应商，你只在那边加的保持不动；那边没装 Fast 组件时不带 `-fast` 模型。
Ubuntu 版在 Ubuntu 桌面上使用过；Windows 版已在真机上验证过导入和切号，其它场景欢迎反馈。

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

每次启动软件时，会在后台静默检查一次更新：有新版就弹出升级提示（看到更新说明，确认后才下载），没有新版或检查失败（比如没网）不会打扰你；点“取消”以后工具栏上仍会显示有新版。也可以随时在主界面或托盘手动点“检查更新”。发现新版后确认一次，程序下载对应资产、校验 SHA-256，然后：

- Windows：替换自身并重启。
- Ubuntu（.deb 安装）：下载完成后退出，弹出系统的管理员授权窗口（polkit），自动安装新 .deb 并启动新版；授权被取消或安装失败时仍启动旧版，并在下次启动时提示原因。

检查更新只访问公开的 GitHub Release，不需要 GitHub 账号或令牌；预发布版本不会被当作更新。

## 数据放在哪里

本工具只改自己负责的那一小段，不碰 dsh 的其它内容（其它工具写的凭据、注释、未知键逐字节保留）：

| 内容 | 位置 |
|---|---|
| dsh 当前的 Codex 账号 | `$DSH_HOME/.credentials.yaml` 的 `records["llm-pi-ai/openai-codex"]`（`kind: grant`） |
| API Key | 同一文件的 `refs.<名称>`（名称 = 供应商的 `apiKeyEnv`；新建供应商用 `<供应商ID大写>_API_KEY`） |
| API 供应商 | `$DSH_HOME/profiles/<档案>/cordis.patch.yml` 里 `llm-pi-ai` 的 `config.providers.<ID>` |
| Codex 当前账号（切换目标选 Codex 时） | `$CODEX_HOME/auth.json`（默认 `~/.codex/auth.json`）的 `tokens` 与 `last_refresh`，其它键不动 |
| OpenCode 当前账号（切换目标选 OpenCode 时） | 不直接读写文件，通过 OpenCode 命令行 `opencode api …` 操作它的 `openai` 凭据 |
| 全部 Codex 账号（多账号） | 加密账号库：Linux `~/.config/DshAccountManager/accounts.vault`，Windows `%LOCALAPPDATA%\DshAccountManager\accounts.vault` |
| 导入的 Cockpit 原始字段缓存 | 账号库同目录的 `account-manager-state.json`（敏感字段已密封） |
| 加密备份 | Linux `~/.local/share/DshAccountManager/Backups`，Windows `%LOCALAPPDATA%\DshAccountManager\Backups` |
| 设置和日志 | Linux `~/.config/DshAccountManager/`、Windows `%LOCALAPPDATA%\DshAccountManager\`；日志在其中的 `logs/`，超过 10 天的自动清除。0.2.2 及以前放在程序所在目录（如桌面），首次启动 0.2.3 时会自动迁移过来并清除原文件 |

写入与 dsh 自己的文件写入协议兼容（同目录 `<文件>.lock` 锁、临时文件 + 重命名、权限 0600 / 目录 0700，并在锁内重新读取再改自己的键），
所以可以在 dsh 运行时使用。格式不符合 dsh 要求的文件（例如没有 `version: 1` 的旧布局）会被拒绝改写，并给出提示。
详细设计见 [docs/ARCHITECTURE-DSH.md](docs/ARCHITECTURE-DSH.md)。

> **关于第三方插件 `dsh-subscriptions`**：它注册的是自己的 `codex` 路由和账号池（自动轮换），本工具切换的是 dsh 内置的 `openai-codex`。
> 如果 dsh 的默认模型选的是插件的路由，本工具切号不会影响正在用的账号；想让“切哪个就用哪个”，请把默认模型改回 `openai-codex`。本工具不读写该插件的数据。

## 安全边界

- 所有写入（添加 / 删除 / API 保存 / 导入 / 修复引用）先做加密备份；删除后会回读确认。
- 令牌和 Key 不会出现在界面、日志或错误信息里；导出的 JSON 是明文，仅在你明确选择导出时生成。
- 切号只写你勾选的那一个程序（dsh 的当前 Codex 凭据、Codex 的 `auth.json` 或 OpenCode 的当前 openai 凭据），不重启任何程序，也不会自动刷新登录；令牌过期的账号需要重新授权。

## 添加 Codex 账号（浏览器授权）

1. 「添加账号」→「OpenAI OAuth」→「在浏览器中打开」，在 OpenAI 官方页面登录并授权。
2. 正常情况下自动接收本机回调；没有自动完成时，粘贴浏览器地址栏里完整的 `http://localhost:端口/auth/callback?code=...&state=...` 地址，点击「完成授权」。
3. 核对显示的邮箱和工作区，点击「保存账号」。已存在的账号需要确认后才会更新。

授权使用 PKCE 与随机 state，只监听 `127.0.0.1`（优先 1455，被占用时用 1457），10 分钟超时；关闭窗口或切到 API 选项卡会取消授权并释放端口。
添加不会切换已有的当前账号；切换目标是 dsh 且 dsh 还没有当前 Codex 账号时，新账号会成为当前账号（目标是 Codex / OpenCode 时不会替你切）。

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
  Dsh/                       dsh 存储层与后端：DshHome、文件锁与原子写、.credentials.yaml / cordis.patch.yml 编辑、账号库、模型引用扫描与修复
  Accounts/ Quota/ Actions/  账号映射与切换、额度、添加 / 删除 / 编辑
  Import/ Export/ Sync/      Cockpit 格式 JSON 导入导出、WebDAV
  Security/ Updates/         加密与备份、程序内升级
src/AccountManager.App/      Avalonia 界面（MVVM）
tests/                       单元测试；与 dsh 的互操作测试在本机装有 dsh 和 node 时运行，否则自动跳过
```

测试全部使用临时的 `DSH_HOME` 和应用数据目录，不会触碰真实的 `~/.dsh`。

## 其他说明

- 界面只有一套 XAML，两个平台共用。Linux 使用已安装的系统字体（优先黑体 / 微软雅黑 / Noto Sans CJK SC / 文泉驿），可用环境变量 `DAM_UI_FONT` 指定字体族。
- 界面跟随系统缩放；可用区域放不下设计最小尺寸（1000×560）时整体按比例缩小，需要固定倍数时可设置 `AVALONIA_GLOBAL_SCALE_FACTOR`。
- OAuth 授权和额度查询沿用系统的代理设置（Windows 系统代理、Linux 的 `http_proxy` 等环境变量）。

## 许可证

[MIT](LICENSE)
