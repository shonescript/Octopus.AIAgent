# Octopus 通用进程内 AIAgent 接入方案

> **修订版已批准 · 已实现，待用户验收**　2026-12-28　基线为 Octopus `a8878192`（FreeHand P5）。方案版本为 `8fcde466`。参见[联合验收记录](AIAgent联合验收记录.md)和当前代码入口。

## 1. 产品定位与使用体验

**AIAgent 是 Octopus 内置的通用 Agent，也是今后定制 Agent 的运行基础。** 用户可以直接对话、处理项目文件、运行命令、运用技能、参考长期记忆和调用 MCP 工具。开发者可以在同一个 Microsoft Agent Framework（MAF）运行循环上组合不同的指令、上下文来源和工具。FreeHand 保留现有独立入口和轻量行为。

| 能力 | FreeHand 已有行为 | AIAgent 本次交付 |
|---|---|---|
| 桌面入口 | 本机项目和本机 Git worktree，GUI 标签 | 与 FreeHand 并列，可同时打开，使用独立的会话与历史 |
| 模型 | 已配置的 Chat Completions 和 Responses 供应商 | 共用模型选择、凭据读取、流式输出、用量和停止机制 |
| 本地操作与文件 | 前后台 Bash，附件提供路径，获准后可直接读写磁盘 | 完整复用，支持未附加的文件、构建、测试和跨回合后台任务 |
| 权限 | 每次询问、完全访问，保留插件约束 | 同一套审批与记录机制覆盖 Bash、模型发起的技能读取和 MCP 调用 |
| 模型上下文 | 可编辑的 transcript、有效备份，展示历史和审批独立保存 | 保留编辑与恢复能力，支持多种工具的请求与结果配对 |
| 通用能力 | 沿用现有项目规则和工具范围 | 接入 Octopus 的技能、全局及项目记忆、MCP、插件和自定义 Agent 文件 |

**典型使用过程**

1. 用户在 Octopus 设置中维护一份全局写作偏好、一个全局技能和一个分配给 AIAgent 的 MCP 文档服务。打开本机项目的 worktree，选择 AIAgent、供应商、模型和「每次询问」。
2. 在输入框选择项目中的“发布说明助手”，附上变更记录的路径，选择技能并发送“结合本周变更和文档服务，更新发布说明并运行校验”。
3. AIAgent 获得本工作区规则、全局偏好、选定的技能和可用工具声明。用户分别决定是否允许查询 MCP、运行查看变更的命令、写入文件和启动后台校验。拒绝某项后其余工具仍按各自权限处理。
4. 文件写入后可在现有编辑器和 Git 视图查看变化。后台校验在回复结束后继续运行。关闭本会话的文档服务，下一回合仍能使用 Bash、技能和记忆。另一个项目继承同一份全局偏好，独立解析自己的项目规则、技能和服务。

**运行范围**　`aiagent` 是桌面内置 ID。MAF 和工具编排在 Octopus 进程内运行，无需安装 Agent CLI、启动外部 ACP 会话或为 AIAgent 开监听端口。Bash 和 stdio MCP 可按需创建本地子进程。推理位置由供应商决定，MCP 也可能连接远端。发送前可查看生效的上下文来源、目标供应商、服务和权限。使用远端服务时，记忆、所用技能、提示与工具结果可能发给模型供应商，MCP 服务收到对应的调用参数。

## 2. 共用实现与扩展方式

[FreeHandLoop](../src/Octopus.FreeHand/FreeHandLoop.cs) 和 [AiAgentLoop](../src/Octopus.AiAgent/AiAgentLoop.cs) 通过 [InProcessLoop](../src/Octopus.InProcessAgents/InProcessLoop.cs) 共用基于 MAF `ChatClientAgent` 的双协议工具循环。以通过验收的 [FreeHand 设计与实现](FreeHand移植实施方案.md) 为本地能力基线。ShoneCode 仅供对照 MAF 用法，构建和运行均不依赖相邻仓库。沿用 [集中依赖版本](../Directory.Packages.props) 中的 `Microsoft.Agents.AI` 1.29.0、`Microsoft.Extensions.AI` 和 `Microsoft.Extensions.AI.OpenAI` 11.0.1。

```mermaid
flowchart TD
  UI["启动器、会话标签、输入框"] --> F["桌面传输工厂按 Agent ID 分流"]
  F -->|外部 Agent| ACP["原 ACP 工厂"]
  F -->|freehand| FH["FreeHand 会话与原有工具范围"]
  F -->|aiagent| AI["AIAgent 会话与当前定义"]
  OCT["Octopus 技能、记忆、自定义指令、插件和 MCP"] --> C["解析本回合上下文与工具清单"]
  AI --> C
  C --> L["MAF 流式请求与宿主工具循环"]
  FH --> L
  L --> M["Chat Completions 或 Responses"]
  M --> L
  L --> G["校验调用、插件策略、审批、记录决定"]
  G --> B["共用 Bash 与后台任务"]
  G --> S["AIAgent 技能资源读取"]
  G --> T["AIAgent MCP 会话与插件工具"]
  B --> R["按调用 ID 配对结果"]
  S --> R
  T --> R
  R --> L
  L -.-> UI
```

| 实现位置 | 职责 |
|---|---|
| `src/Octopus.InProcessAgents/` | 无 UI 的共用库。从 FreeHand 提取模型客户端、流结束校验、分轮请求与结果配对、Bash、后台任务、上下文校验和会话锁等通用机制。保留可注入的工具声明、参数解析、上下文读写和事件接口 |
| [Octopus.FreeHand](../src/Octopus.FreeHand/) | 保留原入口、指令、仅 Bash 的工具契约、磁盘格式和开关。用薄适配接入共用实现，既有会话无需迁移 |
| `src/Octopus.AiAgent/` | 无 UI 的通用 Agent 库。提供默认定义、回合上下文组装、工具注册与分派、多工具 transcript、会话持久化。通过接口消费 Octopus 公共服务 |
| [Agents](../src/Octopus.Agents/)、[Plugins](../src/Octopus.Plugins/)、[Runtime](../src/Octopus.Runtime/) | 在原服务旁补充记忆解析、技能发现、MCP 会话客户端和插件按作用域筛选的能力。沿用现有配置、信任、密钥和插件授权来源 |
| [Octopus.App](../src/Octopus.App/)、[组合根](../src/Octopus.App/Composition/AwAppRegistration.cs) | 在 `AgentGui/InProcess/` 共用桌面绑定、模型选择、审批与事件桥。在 `AgentGui/AiAgent/` 组装 AIAgent 的定义、服务适配及会话。界面负责选择、展示和交互 |

两个 Agent 库均依赖共用库，彼此独立。共用库不依赖 App、AwAUI、ACP 或具体 Agent。系统差异继续通过 Platform 注入。新项目和测试纳入 [Octopus.slnx](../Octopus.slnx)，遵循集中版本、源生成 JSON 和现有发布配置。

### 可定制的最小契约

- **定义**　`AiAgentDefinition` 包含稳定标识、显示信息、基础指令、默认模型偏好、允许的上下文来源和工具集合。内置通用定义默认开放本方案的全部能力。模型偏好仍受用户选择、供应商可用性和团队策略约束。
- **上下文**　`IAiAgentContextProvider` 按会话绑定生成带来源、作用域、版本和长度的片段。内置提供者覆盖工作目录、项目规则、记忆、技能和自定义指令。宿主统一处理顺序、去重、预算和刷新。
- **工具**　`IAiAgentToolSource` 提供稳定标识、给模型的名称、输入 schema、来源与执行入口。Bash、技能读取、MCP 和已授权插件都通过注册表分派。只把声明发给 MAF，执行入口保留在宿主。新增工具自动经过同一套校验、审批、取消、用量与历史机制。
- **约束**　先按 Octopus 的会话覆盖规则解析用户的有效选择，再与定义允许的能力、设备及项目策略、插件授权取交集。自定义指令、技能正文、记忆和工具输出均不能修改宿主权限。工具筛选只约束可分派的工具，允许 Bash 仍意味着当前用户的系统访问能力。

**本次提供可用的定制入口。** 复用 [自定义文件发现](../src/Octopus.Plugins/Customizations/AgentCustomizationService.cs)、`Agents.Customizations.AgentFileLocations` 和 [CustomAgentPromptTracker.BuildActivation](../src/Octopus.Plugins/Customizations/CustomAgentPrompt.cs)，让用户在 AIAgent 输入框选择、切换和取消已有自定义 Agent。文件提供角色指令。[桌面会话](../src/Octopus.App/AgentGui/InProcess/InProcessSession.cs) 在提交受理时写入所选角色 ID，受理前失败时保留选择与草稿。每次调用模型都装配一份当前生效的角色指令，包括同回合工具续答和后续回合。切换或取消时替换或移除指令，不将激活文本写入 transcript。自定义文件不能声明可执行委托、改写服务地址或授予完全访问。开发者可通过依赖注入注册更窄的定义及新的上下文或工具来源，无需再写会话循环、传输层或插件系统。

## 3. 与 FreeHand 一致的本地能力

### 文件、命令和后台任务

- **文件上下文**　沿用 `SelectedPaths` 和实际工作目录。普通附件、拖放及文件提及仅带路径，不自动上传文件正文或编辑器未保存缓冲。路径供模型定位，命令可以访问未附加的文件。模型可经获准的 Bash 直接读取、创建、修改、删除文件并执行 Git、构建和测试命令。写入立即影响磁盘，沿用编辑器的外部变更提示和 Git 差异查看，无需另行接受或保存。
- **执行环境**　复用 [FreeHandShell](../src/Octopus.InProcessAgents/Shell/FreeHandShell.cs) 和平台定位。Windows 使用 Git Bash，Linux 和 macOS 使用 bash。命令以当前用户权限运行，工作目录设为会话绑定的项目或 worktree 根。**工作目录不提供沙箱隔离**，命令可以访问当前用户有权限访问的其他位置。缺少 Bash 时明确提示并移除该工具，下一回合重新检测，对话、技能、记忆和可用的 MCP 仍能工作。
- **前台**　共用 `bash(command, description, timeout_s, background)`。默认前台，超时默认 120 秒，可设 1 至 86,400 秒。返回状态、退出码、输出及截断标记，沿用 40,000 字符上限。取消和超时终止受管进程树。
- **后台**　复用 [BackgroundJobRegistry](../src/Octopus.InProcessAgents/Shell/BackgroundJobRegistry.cs) 和 [BackgroundJobLog](../src/Octopus.InProcessAgents/Shell/BackgroundJobLog.cs)。启动返回任务 ID，最终状态、输出、复制和终止在「后台终端」提供。日志按行脱敏，单文件上限 1 MiB，按现有规则清理超过 7 天的日志。后台输出不自动送入后续模型请求。
- **停止范围**　正常回合结束保留后台任务。停止当前回合只清理该回合启动的任务，用户也可单独终止指定任务。关标签、清空、切换历史会话或退出应用时清理原会话全部任务。重启仅回放状态，缺终态的任务显示「已中断，结果未知」，不按旧 PID 操作进程。

### 权限与工具执行

从 [InProcessApprovalBridge](../src/Octopus.App/AgentGui/InProcess/InProcessApprovalBridge.cs) 和 [AwAgentTurnBridge](../src/Octopus.App/AgentGui/Live/AwAgentTurnBridge.cs) 提取共用决策逻辑。新会话默认「每次询问」。

| 权限 | 有效行为 |
|---|---|
| 每次询问 `default` | 每条模型工具请求独立选择「允许本次」或「拒绝本次」。同批多条依次处理，前一条许可不延续 |
| 完全访问 `full` | 对当前可用的工具自动作出许可并记录来源。界面明确提示命令可直接改动文件、服务可能对外发送数据或产生外部操作。团队禁用、插件拒绝和强制询问仍然生效 |

1. 审批卡列出工具来源及实际操作。Bash 显示命令、目录、前后台和超时。技能显示技能名、来源和资源。MCP 显示服务、原工具名、目标及脱敏参数，明确哪些数据将发往服务。
2. 许可绑定 Agent 定义、会话、工作区、回合、调用 ID、随机请求 ID、参数摘要和权限修订号。技能读取另绑定来源 ID、资源相对路径和内容版本，MCP 调用另绑定服务配置及工具版本。审批前记录请求，**决定写入成功后才可执行**。双击、超时、取消和迟到响应只能结算一次。
3. 执行前复核绑定、策略和工具可用性。切换权限使未消费的自动许可失效，已展示的人工卡仍需人工决定。技能内容或服务配置变化时，旧许可不能用于新版本或同名替代项。拒绝、撤销和审计失败均不得触发调用。操作已发生时，停止不能保证撤回磁盘改动或远端副作用。

## 4. 全局接入 Octopus 公共基础设施

**一处管理，按当前会话生效。** AIAgent 与今后基于它的定制 Agent 直接读取 Octopus 已有设置与服务。用户无需为每个项目重新配置全局资源，也无需先将技能同步到某个 CLI。全局配置适用于所有符合条件的会话，项目内容按会话绑定的 worktree 解析，会话选择仅影响当前标签。项目切换、排队发送和历史重开都不能借用当前前台标签的工作目录。

### 4.1 技能

| 来源 | 接入方式 |
|---|---|
| 配置的技能目录 | 按 [SkillLocations](../src/Octopus.Core/Settings/AppSettingsModel.cs) 启用状态和顺序调用 `AgentCustomizationService.Discover`。相对目录以当前 worktree 为根，用户目录按现有规则展开 |
| 全局及项目技能库 | 将 [ISkillLibraryService](../src/Octopus.Plugins/Skills/SkillLibraryService.cs) 注册为共享服务。读取应用数据目录下的 `skills/` 和工作区的 `.octopus/skills/`，覆盖用户从目录、压缩包或 URL 导入的技能 |
| 内置及插件技能 | 纳入 [AwBuiltinSkills](../src/Octopus.App/AgentGui/AwBuiltinSkills.cs) 中的内置技能以及已启用、已授权且适用于本会话的 [插件技能贡献](../src/Octopus.Plugins/Manifests/ContributionReader.cs) |

- [技能设置页](../src/Octopus.App/Settings/Skills/AwSkillsPageView.awaui)、输入框的 `/`、`@`、技能标签、草稿恢复和实际请求共享一份有效目录。消除只识别两项内置技能、禁用目录被默认路径补回、设置页打开前技能库尚未初始化的差异。技能与插件命令分组，选择技能不会触发同名命令。
- 规范路径相同的条目只保留一份。已配置目录内沿用先发现者优先。跨来源同名时按配置目录、项目技能库、全局技能库、内置、插件依次确定默认项，显示冲突和来源。显式选择绑定稳定来源 ID，来源失效时提示重新选择，禁止悄悄替换。
- 默认只向模型提供技能名称、说明和来源标识。给发现服务补充只返回元数据的入口，读取前先校验来源与链接目标，按上限解析文件头，避免为列目录加载所有技能正文。用户明确选用时按需注入该技能的 `SKILL.md`，保留内置技能已有的附加提示。模型自主选用时通过受审批的 `load_skill` 读取指定技能或其相对文本资源。只允许已发现且仍有效的技能，校验目录、链接目标、资源路径、编码与大小。技能正文按来源标注，执行其中脚本仍须另行申请 Bash。
- 显式选定内容缺失或超限时保留草稿并指明原因。禁用、删除或撤回插件授权后移除目录项并拒绝未执行的读取。技能库变动在下一次发送时可见，无需重启。

### 4.2 全局记忆、项目规则和任务记忆

现有 [技能与记忆设置页](../src/Octopus.App/Settings/Skills/AwSkillsPageView.awaui) 与 [IProjectMemoryService](../src/Octopus.Agents/Memory/ProjectMemoryService.cs) 使用不同文件。新增只读解析层供设置预览和会话组装共用，保留各自原有编辑与存储位置。按下表顺序合并，项目规则比全局偏好更具体。

| 层次 | 读取位置与处理规则 |
|---|---|
| 全局记忆 | 复用 `IProjectMemoryService.Inspect` 的路径规则，读取 `<DataDirectory>/memory/global.md`，再读用户在设置页维护的 `<DataDirectory>/MEMORY.md`。两份都存在时按来源标明，内容相同只注入一次 |
| 项目记忆 | 读取 `<工作区>/.octopus/memory.md`。设置页明确显示本次编辑和预览对应的项目或 worktree，避免编辑主目录而会话使用另一目录 |
| 项目指令 | 与 FreeHand 一致，优先读取工作区根的 `AGENTS.md`，缺失时回退到 `CLAUDE.md`。识别 Octopus 生成的托管占位、引用块及纯 `@AGENTS.md` 指针，保留用户正文。预览显示实际采用的文件和回退原因 |
| 会话任务记忆 | 复用 [AwSessionTaskMemory](../src/Octopus.App/AgentGui/Live/AwSessionTaskMemory.cs) 的任务摘要和继续语义。按需从当前有效的 transcript 与会话任务生成检查点，压缩、删除或修复上下文后重新计算。摘要不跨会话、不写入全局文件 |

在公共记忆服务中增加受限读取入口。仅访问约定的配置来源，打开前校验工作区、作用域和链接目标，读取时限制长度，避免先读取全文再裁剪。沿用 FreeHand 的项目指令 32,768 字符上限，截断或跳过时显示来源和原因，不递归展开任意文件指针。发送、重开和预览均不调用 `SaveAndSync`，不改用户文件，不注入 Bot 私有记忆。用户在原设置页保存修改后，下一回合加载最新内容。技能和记忆的自动装配只读，模型主动改动文件仍走本地工具审批。

### 4.3 MCP 的配置、发现和执行

**配置与选择**

1. 在 [MCP 设置](../src/Octopus.App/Settings/Mcp/AwMcpWorkbenchLogic.cs) 的分配目标中加入 AIAgent。启动面板、[会话标题栏](../src/Octopus.App/AgentGui/AwAgentConversationHeaderView.awaui) 和管理入口提供当前会话的服务选择。区分已配置、已选、连接中、可用和失败，显示来源、工具数和脱敏错误。
2. 先由 [ITeamConfigService](../src/Octopus.Storage/TeamConfigService.cs) 按绑定项目和工作目录解析受信配置。使用 [McpConfigInjector](../src/Octopus.Agents/Mcp/McpConfigInjector.cs) 的 `ListSessionCandidates`、`ResolveForAgent` 和 `FilterLegacyAcpServers`。同名服务按本机项目、受信团队文件、团队云、全局用户的顺序优先。兼容现有旧版 ACP 配置，重复项只保留有效来源。
3. 沿用 `Launch.McpServers` 语义。`null` 继承默认启用并分配给 `aiagent` 的服务，`[]` 关闭会话可选服务，显式名单可选择作用域内默认未启用或未分配的条目。该选择不改全局设置。所有来源合并后再次执行团队信任、`BlockedMcpNames`、插件授权和会话限制。
4. 复用 [PluginMcpServer](../src/Octopus.Runtime/Plugins/PluginMcpServer.cs) 解析获准的 `mcp.servers` 静态及动态服务。对 `mcp.tools` 补齐按 Agent、工作区、插件和授权筛选的列举及调用入口，在进程内转发。保留实际插件来源，避免无作用域地列出全部工具。不自动加入协作、Bot 专用服务、令牌或免审规则。

**会话运行**

- [McpJsonRpcClient](../src/Octopus.Agents/Mcp/McpJsonRpcClient.cs) 已有设置页探测与单次调用。基于现有实现补充 `IMcpToolSession`，按桌面会话和服务配置持有连接。覆盖以绑定目录启动的 stdio、Streamable HTTP 和传统 SSE，处理初始化、会话 ID、分页 `tools/list`、工具清单变更与关闭。仅对有效且已选的可信配置按需连接。启用时提示发现工具本身就可能启动进程或联网，浏览历史不探测服务。
- 为「来源、服务、原始工具名」生成稳定且符合两种模型协议约束的唯一别名，保留反查表。验证输入 schema，避免同名工具互相覆盖或占用 `bash`、`load_skill`。只发布成功发现且校验通过的声明，模型调用不能改写 MCP 服务的启动命令、连接地址或请求头。
- 通过统一审批后才分派 `tools/call`。按工具 ID 返回有界的文本或结构化结果。区分正常返回、`isError`、协议错误、超时、取消和结果未知。单服务故障独立显示，其他服务和本地功能保持可用。已发送且结果未知的操作不自动重试。
- 会话开关和配置更新只刷新受影响的连接与声明。新增服务下一回合可用，撤销立即阻止后续分派并取消相关等待，尽力取消在途调用。挂起和关闭释放连接、插件租约及受管进程树。切换 MCP 不重启 Agent，不终止后台 Bash。
- 沿用 [McpSecretReference](../src/Octopus.Core/Mcp/McpModels.cs)、[JsonSettingsStore](../src/Octopus.Storage/JsonSettingsStore.cs) 和 `ISecretStore` 处理环境变量和请求头。仅在连接端使用所需凭据，不向模型、审批记录、历史、日志或导出提供凭据、原始 RPC 报文和服务错误体。结果展示与回传前做脱敏和长度检查。

## 5. 模型请求与会话状态

### 一次发送如何执行

1. **受理输入**　沿用 [AwAcpSessionController](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.cs) 的队列、预算、发送前插件拦截和草稿恢复。分开传递可见原文、实际提示、路径、技能 ID 和定制选择。同一会话串行，不同标签可并行。排队项在实际发送时重新校验绑定和资源。受理回调只触发一次。
2. **确定模型和上下文**　复用 [后端解析](../src/Octopus.App/AgentGui/InProcess/InProcessBackendResolver.cs) 和 [ChatClientFactory](../src/Octopus.InProcessAgents/Model/ChatClientFactory.cs)，只使用已启用、协议匹配的直连供应商，排除依赖临时代理的团队和 CoWork 记录。沿用 HTTPS 或回环 HTTP、凭据现取、请求头过滤、禁止自动重定向和隐式重试等约束。每回合按绑定组装基础指令、工作目录、全局及项目记忆、当前角色、技能、获准的插件上下文和工具声明。动态来源与对话正文分开，给模型明确标记来源。保留用户当前请求和完整工具对，目录摘要与可选片段按模型预算裁剪并提示。必要内容放不下时明确报错。
3. **调用 MAF**　以 `ChatClientAgent` 作为 `Microsoft.Agents.AI.AIAgent` 实现，使用 `UseProvidedChatClientAsIs = true` 和 `AIFunctionFactory.CreateDeclaration`。每次 `RunStreamingAsync` 从宿主校验后的 transcript 和当前回合上下文构造输入。宿主独占工具循环，不挂自动函数执行中间件，不让 MAF 的另一份会话历史或供应商会话缓存叠加。Responses 关闭服务端存储，不续用 `ConversationId` 或 `previous_response_id`。
4. **处理流**　共用 [ChatStreamPolicy](../src/Octopus.InProcessAgents/Model/ChatStreamPolicy.cs) 及 [StreamMapper](../src/Octopus.InProcessAgents/Model/StreamMapper.cs) 的流结束和用量语义，扩展工具解析。文本实时展示。Chat Completions 需要合法结束原因和 `[DONE]`，Responses 需要成功的 `response.completed`。整批校验结束状态、调用 ID、工具映射与参数，截断、重复 ID、未知工具或参数错误均不得触发该批审批或执行。纯工具响应有效，既无文本又无合法工具调用时才判为空回复。
5. **分派与续答**　按原顺序逐个审批、执行。每个已结算调用用原 ID 产生唯一的 `FunctionResultContent`，拒绝也有明确结果。每完成一个调用就保存有效工具对。批次中途取消时停止模型请求，只保存已结算的完整配对，下次发送和重开时均不带未完成的调用。按请求取最后一份用量快照，回合累加并单列缓存命中。沿用 FreeHand 每回合最多 32 次模型请求的上限，最后一次仍请求工具则停止并提示。

### 上下文与恢复

AIAgent 会话使用独立的 `aiagent/v1/<项目 ID>/ai-<32 位 GUID>/`。与 FreeHand 共用文件锁、原子替换和恢复流程，保留各自的文档格式。FreeHand 的 [transcript](../src/Octopus.InProcessAgents/Context/FreeHandTranscript.cs) 只支持 Bash，AIAgent 单独定义通用工具对，包含回合与调用 ID、工具来源、名称、已处理的参数和结果。

| 数据 | 恢复和使用规则 |
|---|---|
| `meta.json`、`session.lock` | 校验 Agent 定义、项目、worktree、规范目录、供应商、协议和端点指纹。独占打开，已打开时聚焦原标签。保留会话选择和来源标识，重开重新核实有效性 |
| `model/transcript.json`、`model/last-good.json` | 模型可经授权的前台 Bash 精简本会话内容。复用 [FreeHandContext](../src/Octopus.InProcessAgents/Context/FreeHandContext.cs) 的有效备份与校验流程。校验版本、会话 ID、角色、调用 ID 和完整配对，合并本轮已完成结果后供下一次请求使用。无效编辑回退并提示，重启遇损坏允许只读查看和显式恢复备份 |
| `history/events.jsonl`、`approvals/decisions.jsonl`、`jobs/` | 独立保留时间线、工具摘要、权限来源、用量、任务结果及日志。回放只恢复显示，不重发请求、不执行历史工具、不复用许可、不把历史补回 transcript |

**动态来源的生命周期**　同一回合复用已解析的上下文，下一回合刷新。自动注入的记忆、技能目录、选定技能正文、插件片段和工具声明不永久拼入用户消息。切换自定义指令时替换当前生效的片段。撤销立即影响后续工具授权。模型先前已收到的内容无法收回，已获准的工具结果和回复可能仍在 transcript 中。清空对话生成新会话 ID。模型从 transcript 删除的旧对话不得通过任务摘要、缓存或时间线重新出现。

**关闭与切换**　沿用重启恢复开关、手动重开、快速关闭再打开时等待释放的行为。同一供应商与端点可在空闲时切换模型。切换 Agent、运行定义或供应商另开标签，协议或端点变化阻止旧会话继续发送。运行、审批、队列或后台任务未结束时禁止空闲回收。停止时取消模型流及等待中的调用，丢弃旧会话迟到事件，关闭时等待任务和服务释放后再解锁。

## 6. 桌面集成与兼容性

[共用工作台逻辑](../src/Octopus.App/Runtime/AwWorkbenchRuntime.InProcess.cs) 仅为 FreeHand 清空 `McpServers`、移除服务入口并跳过自定义 Agent 和任务记忆。[AIAgent 工作台逻辑](../src/Octopus.App/Runtime/AwWorkbenchRuntime.AiAgent.cs) 按实际工作区解析资源和会话选择。由内置定义统一声明 Bash、后台任务、可编辑上下文、技能、记忆、MCP 和自定义指令等能力，界面与执行端使用同一来源。

| 入口 | 本次改动 |
|---|---|
| [DesktopAgentCatalog](../src/Octopus.App/AgentGui/InProcess/DesktopAgentCatalog.cs)、[桌面传输工厂](../src/Octopus.App/AgentGui/InProcess/DesktopAgentTransportFactory.cs) | 按保留 ID 注册和分流。新增独立开关 `OCTOPUS_AIAGENT=0`，保留 `OCTOPUS_FREEHAND`。禁用时保留历史，拒绝同名外部条目或插件接管 |
| [启动面板](../src/Octopus.App/Launcher/AwAgentLaunchPanel.awaui)、[启动菜单](../src/Octopus.App/Launcher/AwLauncherMenuView.awaui)、[模型选择器](../src/Octopus.App/AgentGui/AwEnginePickerView.awaui) | 增加内置标识和图标，提供供应商、模型、权限及 MCP 选择。隐藏外部 CLI 安装、登录和终端切换等无关选项 |
| [工作台](../src/Octopus.App/Runtime/AwWorkbenchRuntime.cs)、[Shell](../src/Octopus.App/Shell/OctopusAwShell.awaui) | 统一项目默认值、快捷启动、恢复、目录绑定、设置页工作区和服务候选解析。模型或服务不可用时提供对应设置入口 |
| [IAwAgentTransport](../src/Octopus.App/AgentGui/Live/IAwAgentTransport.cs)、[会话控制器](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.cs) | 在后端准备和传输创建两处校验身份。通过 `AwAcpAgentTransport` 的会话委托适配 `IAcpSession`，共用进程内提交、事件与停止接口。外部 ACP 保留原工厂 |
| [输入框](../src/Octopus.App/AgentGui/AwAgentComposerView.awaui)、[状态模型](../src/Octopus.App/AgentGui/AwAgentGuiModels.cs)、[回合桥](../src/Octopus.App/AgentGui/Live/AwAgentTurnBridge.cs) | 接通自定义 Agent、技能选择、上下文来源、工具步骤、审批、后台终端、MCP 状态、预算和用量。新增文案同步更新资源枚举及中英文 XLIFF |
| [控制器历史](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.History.cs)、[工作台历史](../src/Octopus.App/Runtime/AwWorkbenchRuntime.SessionHistory.cs) | 选择对应会话存储与回放器。保留 FreeHand 的 `freehand/v1`、`fh-`、旧协议指纹和原日志格式，跳过外部会话索引和跨 Agent 接力 |

**宿主边界**　入口和执行端均验证本机项目、worktree、设备、标签归属与团队策略。无效绑定明确拒绝，避免降级到外部命令。此次面向桌面 GUI，不增加远程附着、SSH、沙箱、Bot、协作派发、定时任务、CLI、云主机和移动端入口，不修改共享通信协议。公共服务和插件可按授权向 AIAgent 提供能力，不能由此获得创建或控制本地会话的权限。

## 7. 一次性交付和联合验收

本次一次完成共享实现、AIAgent、公共服务接入、双语界面、测试和验收记录。以下各项在同一版本联合验收。

| 验收项 | 可复核的通过条件 |
|---|---|
| 通用性与定制 | 默认 AIAgent 可直接对话和工作。用已有自定义 Agent 文件运行第 1 节场景，验证角色在同回合续答及连续两次发送中各出现一次，切换、修改和取消后旧指令不再注入，发送失败仍能重发。测试中注册一个仅提供部分工具的定义和一个新工具来源，无需复制模型循环，未开放工具不可调用 |
| 本地能力等价 | 对 FreeHand 与 AIAgent 运行同一组用例。只附路径时首包不含文件正文，获准后可读取未附加文件、写入临时项目、运行测试。验证中文和空格路径、前台截断、超时、后台跨回合、按任务停止、关闭清理和无 Bash 降级 |
| 两种模型协议 | 以本机模拟 SSE 实际跑通「选用技能 → MCP 查询 → Bash 执行 → 回复 → 下一回合」。检查真实请求体、调用 ID、用量和工具结果。截断、错误及同批非法请求零执行，无自动重试 |
| 权限与撤销 | 混合工具批次中逐条拒绝或允许，验证完全访问、插件拒绝和强制询问、切换权限、审批期间技能被替换、撤回服务、双击、超时、取消及审计写失败。以实际执行次数和审批日志核对，拒绝项均未执行 |
| 技能与记忆 | 在两个项目及两个 worktree 放置不同标记。全局技能和偏好共享，项目内容不串用。验证目录禁用、技能库导入、内置及插件技能、重名、按需加载、资源越界。两组记忆文件均能生效，同文和引用不重复，设置修改下一回合可见，启动和恢复不写记忆文件 |
| MCP | 以本地测试服务覆盖 stdio、Streamable HTTP、传统 SSE、插件工具、分页和同名工具。验证全局分配、团队信任与禁用、会话三种选择、真实 `tools/call`、`isError`、超时未知、断开清理和凭据隔离。开关服务期间后台 Bash 持续运行 |
| 会话与隔离 | 编辑并删除一段旧对话，下一次请求及重启后均不含该段，时间线仍可见。同批首条工具完成、第二条取消后，续聊及重开只保留首条配对。覆盖备份恢复、独占锁、快速重开、空闲挂起、跨供应商和工作区隔离。单纯回放时模型、命令、技能读取和 MCP 连接及调用计数均为零 |
| 桌面回归 | AIAgent、FreeHand、外部 ACP 可并行使用。覆盖两个开关的四种组合、同名冲突、旧 FreeHand 会话和不支持的宿主。用隔离环境的 AwAUI 实窗核对启动、技能、记忆来源、MCP 选择和调用、审批、后台任务及重开 |

**验证依据**　新增 `tests/Octopus.AiAgent.Tests` 及共用能力契约测试。扩展 [FreeHand 核心测试](../tests/Octopus.FreeHand.Tests/)、[桌面目录测试](../tests/Octopus.App.Tests/FreeHandCatalogTests.cs)、[执行测试](../tests/Octopus.App.Tests/FreeHandExecutionTests.cs)、[技能库测试](../tests/Octopus.Plugins.Tests/SkillLibraryTests.cs)、[项目记忆测试](../tests/Octopus.Agents.Tests/ProjectMemoryServiceTests.cs)、[MCP 选择测试](../tests/Octopus.Agents.Tests/McpConfigInjectorSessionOverrideTests.cs)、[MCP 工作台测试](../tests/Octopus.App.Tests/McpWorkbenchTests.cs) 和 [凭据测试](../tests/Octopus.Storage.Tests/McpSecretAndPermissionsTests.cs)。测试使用临时目录、隔离设置和本地模拟服务，不读取真实用户数据。

**工程检查**　执行 `dotnet format Octopus.slnx`、`dotnet format whitespace Octopus.slnx --verify-no-changes`、`dotnet build Octopus.slnx -c Release` 及相关非界面测试项目。桌面单类使用已构建的测试宿主，完整桌面测试用 `tools/run-app-tests.sh -c Release`。提交验收时附脱敏请求、工具执行次数、文件变化、界面截图和回归结果，分别注明本地模拟、实机验证及未覆盖环境。沿用 FreeHand 的 .NET 11 常规桌面构建验收，不自动发布。

**交付范围**　通用可扩展的 AIAgent、与 FreeHand 等价的本地能力，以及 Octopus 技能、记忆、MCP 和自定义 Agent 的接入。验证环境、已知基线问题及复核方法见[联合验收记录](AIAgent联合验收记录.md)。
