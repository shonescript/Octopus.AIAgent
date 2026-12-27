# Octopus 系统架构

> 2026-12-27 · Octopus `22541249` · 根据 [主解决方案](../Octopus.slnx)、[移动解决方案](../Octopus.Mobile.slnx)、各项目引用和运行时代码整理。范围为本仓库的客户端、运行时和云主机程序。服务端、Relay 和插件市场只描述本仓库可见的接口。FreeHand 的接入建议见[内部 Agent 实现评估](内部Agent实现评估.md)。

## 1. 一分钟理解 Octopus

Octopus 是以**项目和长生命周期会话**为中心的智能体开发环境（ADE）。用户选择在哪台设备、哪个工作目录、用哪个 Agent 和模型完成任务。平台负责启动、连接、呈现、审批和恢复。当前目录中的编码 Agent 自行执行模型与工具循环，Octopus 还提供编辑器内直接调用模型的能力。

理解这个系统，先区分三个问题。

| 问题 | 负责的对象 | 影响 |
|---|---|---|
| 工作在哪里执行 | `Project`、`ProjectWorkspace`、设备绑定、SSH 与沙箱配置 | 决定工作目录、文件归属、进程和凭据所在的主机 |
| 谁持有会话 | 桌面控制器、无界面会话管理器或另一台主机 | 切换窗口、手机接入、重连时尽量复用原会话，避免重复启动 |
| 交互如何呈现 | GUI 的结构化 ACP 消息，或终端的 PTY 字节流 | 决定能否呈现工具卡、统一审批、模型切换、历史回放等能力 |

### 运行拓扑

箭头表示主要调用或连接方向。虚线是另一种部署方式。桌面可以同时作为本地主机和远端设备的客户端。

```mermaid
flowchart TB
  Desk["Octopus.App 桌面"] --> Local["本机 Runtime 与桌面会话"]
  Cli["Octopus.Cli 命令行"] --> Daemon["本机 daemon / 无界面工作区"]
  Desk --> Client["Remote.Client"]
  Cli --> Client
  Phone["Octopus.Mobile 手机与预览"] --> Client
  Client <-->|直连或经 Relay 转发| Host["Remote.Host"]
  Host --> Workspace["IHostWorkspace / HeadlessHostWorkspace"]
  Workspace --> Local
  Workspace --> Daemon
  Workspace --> Cloud["Octopus.Host 云端工作区"]
  Local --> Services["执行端的项目、会话与工具服务"]
  Daemon --> Services
  Cloud --> Services
  Services --> ACP["ACP 会话"]
  Services --> PTY["终端连接"]
  Services --> FS["文件、Git、隧道、沙箱"]
  ACP --> External["本机 Agent 或适配器进程"]
  ACP -.-> Endpoint["远端 ACP 服务"]
  PTY --> Shell["Shell 或 Agent CLI"]
```

**两种远端连接要分开看。** 远端 ACP 服务只提供 Agent 协议端点。Octopus 设备连接还能访问对方授权的项目、文件、Git、终端、会话和桌面。手机连接的是后者。SSH 项目则通过 SSH 配置、命令和远程文件服务操作目标机器，不能据此假设目标机器运行了 Octopus。

## 2. 代码分层与装配

两个解决方案合并去重后共 **33 个生产项目**。主解决方案有 30 个生产项目和 20 个测试项目，包含共享移动 UI 和桌面预览。Android、iOS、Ohos 三个入口只在移动解决方案中。下文项目名省略 `Octopus.` 前缀。

```mermaid
flowchart TD
  App["App"] --> Runtime["Runtime"]
  CLI["Cli"] --> Runtime
  Cloud["Host"] --> Runtime
  App --> UI["Terminal.AwAUI / RemoteDesktop.AwAUI"]
  Mobile["Mobile 与四个入口"] --> UI
  Mobile --> RC["Remote.Client"]
  Runtime --> RH["Remote.Host"]
  Runtime --> RC
  RH --> Wire["Remote"]
  RC --> Wire
  Runtime --> AC["Acp"]
  Runtime --> Plugins["Plugins"]
  Plugins --> Agents["Agents"]
  AC --> Agents
  Agents --> Store["Storage"]
  Runtime --> Work["Git / FileSystem / Ssh / Sandbox / Terminal"]
  Work --> Platform["Platform"]
  Store --> Platform
  Platform --> Core["Core"]
  RC --> Terminal["Terminal"]
  Terminal --> Core
```

图中箭头代表主要编译依赖，省略跨层直引、生成器和部分具体实现。`Core` 和 `Remote` 各自没有项目引用。`Runtime` 直接引用多个功能库，桌面也直接引用其中一部分。阅读时按项目文件判断程序集边界，例如 [Runtime 中的 ItemLaunchService](../src/Octopus.Runtime/Projects/ItemLaunchService.cs) 仍使用 `Octopus.App.Services` 命名空间，运行它无需加载桌面程序。

### 2.1 各入口如何启动

| 入口 | 组装路径 | 特有职责 |
|---|---|---|
| 桌面 `App` | [Program](../src/Octopus.App/Program.cs) → [AwAppHost](../src/Octopus.App/Composition/AwAppHost.cs) → [AwAppRegistration](../src/Octopus.App/Composition/AwAppRegistration.cs) | 先注册共享运行时，再装配 AwAUI、主线程调度、Jaunt、更新和工作台，替换会话宿主并接入桌面已有会话 |
| 云主机 `Host` | [Program](../src/Octopus.Host/Program.cs) → `AddOctopusHeadlessRuntime` → [HeadlessRuntimeBootstrapper](../src/Octopus.Runtime/Headless/HeadlessRuntimeBootstrapper.cs) | 初始化工作区，启动后台服务和远程访问，处理云端生命周期、活动上报、可选桌面采集 |
| 命令行与 daemon `Cli` | [Program](../src/Octopus.Cli/Program.cs) → [CliContext.Build](../src/Octopus.Cli/CliContext.cs) → `Commands`、`Control`、`HeadlessHostRuntime` | 选择性注册 JSON 存储、Agents、ACP、终端和工作区等服务，刻意省略 SQLite 会话统计。客户端命令与常驻进程通过本机控制接口交互 |
| 手机 `Mobile` | [共享项目](../src/Octopus.Mobile/Octopus.Mobile.csproj) 加 `Mobile.Android`、`Mobile.iOS`、`Mobile.Ohos`、`Mobile.Desktop` | 分平台启动、移动导航、配对、项目与会话、文件和终端。通过 Remote.Client 操作执行端，无需引用 App、Runtime、Storage 或 Acp |

[HeadlessRuntimeRegistration](../src/Octopus.Runtime/Headless/HeadlessRuntimeRegistration.cs) 是桌面和云主机共同使用的注册清单。CLI 有自己的组合根。新增运行时服务时，必须按目标宿主检查这些注册点。

### 2.2 模块地图

| 项目或项目组 | 功能与主要协作关系 |
|---|---|
| [Core](../src/Octopus.Core) | 项目、工作区、Agent 定义与启动选项、设置、Bot、沙箱、用量等共享模型与契约。供运行时、存储和各客户端使用 |
| [Platform](../src/Octopus.Platform) 与 `Platform.Windows`、`Platform.MacOS`、`Platform.Linux` | 抽象路径、登录环境、Shell、进程、系统密钥存储和通知。各入口选择对应平台实现 |
| [Storage](../src/Octopus.Storage) | JSON 保存项目、设置、账号元数据、提供商、Bot、计划及插件状态。SQLite 保存会话统计和生命周期事件。另有原子写入、规范化、备份和团队配置 |
| [Agents](../src/Octopus.Agents) | 合并目录、扫描安装、安装任务、命令编译、订阅账号、提供商、模型选择、会话索引、记忆、MCP 和信号。为 GUI 与终端两路提供启动数据 |
| [Acp](../src/Octopus.Acp) | 解析启动计划、安装适配器、管理 Agent 进程或网络连接，处理 JSON-RPC、协议差异、流式事件、权限和客户端文件/终端回调 |
| [SignalForwarder](../src/Octopus.SignalForwarder) | 独立小程序 `octopus-signal`，由 Agent 钩子调用，经本地 IPC 将状态送回 `Agents/Signals`。App 和 Host 的项目引用用于构建与分发 |
| [Terminal](../src/Octopus.Terminal)、[Terminal.MiniPty](../src/Octopus.Terminal.MiniPty)、[Terminal.AwAUI](../src/Octopus.Terminal.AwAUI) | 分别负责连接契约和启动规划、本机伪终端实现、终端会话和显示输入。远端连接也可使用同一终端控件 |
| [FileSystem](../src/Octopus.FileSystem) 与 [Git](../src/Octopus.Git) | 文件树、内容索引、搜索、监视和读写，以及仓库状态、历史图、差异、合并冲突、worktree。面向桌面和远端工作区服务 |
| [Ssh](../src/Octopus.Ssh) 与 [Sandbox](../src/Octopus.Sandbox) | SSH 主机配置、连接和远程文件树。沙箱管理器按提供方能力创建隔离环境和连接。Docker、Podman、AppleContainer、OpenSandbox 等实现支持的连接方式各异 |
| [Plugins](../src/Octopus.Plugins) 与 [Plugins.Jaunt](../src/Octopus.Plugins.Jaunt) | 前者处理清单、授权、生命周期、API 与技能，后者实现 JS 运行时。宿主注入工作台、文件或设备能力。插件可贡献 Agent 定义、工具和 Bot 渠道 |
| [Runtime](../src/Octopus.Runtime) | 跨模块业务编排，包括项目、工作区、会话、活动、导入、隧道、远端主机与客户端、Bot、协作、计划任务和插件桥接 |
| [Remote](../src/Octopus.Remote) | 独立的消息模型、设备身份、安全通道、连接传输、Relay 与远程桌面协议。由连接两端共同引用 |
| [Remote.Host](../src/Octopus.Remote.Host) 与 [Remote.Client](../src/Octopus.Remote.Client) | 主机侧接收请求并调用 `IHostWorkspace`，客户端管理连接、订阅、远程终端和模型代理。业务操作落在执行端 |
| [RemoteDesktop.AwAUI](../src/Octopus.RemoteDesktop.AwAUI) | 桌面与手机共享的远程桌面会话、视频解码和显示输入控件，依赖 Remote 与 Remote.Client |
| [Updates](../src/Octopus.Updates) 与 [Localization.Generator](../src/Octopus.Localization.Generator) | 前者负责更新检查、清单签名验证与更新流程。后者作为编译期分析器生成本地化访问代码，供桌面和手机使用 |

### 2.3 桌面工作台内部

[AwWorkbenchRuntime](../src/Octopus.App/Runtime/AwWorkbenchRuntime.cs) 协调项目、打开的标签、活动状态和界面刷新。其分文件还处理设备会话、工作区清理、历史、迁移、计划任务、Fleet 与用量预算。一个功能往往跨越以下目录。

| 用户动作 | 桌面侧 | 下层服务 |
|---|---|---|
| 选择项目、创建工作树、打开标签 | `Shell / Sidebar / Workspace / Launcher` | `ProjectService`、`Workspaces`、Git、EngineCatalog |
| 对话、排队、审批、查看活动 | `AgentGui / Activity / Prompts / Voice` | ACP 会话、活动追踪、历史和用量服务 |
| 编辑代码、查看差异、运行和预览 | `Explorer / Files / Terminals / RunConfigs / Preview` | 文件系统、Git、终端、项目运行配置和预览 URL 策略 |
| 多设备分工、自动任务、扩展 | `Remote / Fleet / Collab / Bots / Plugins` | Remote、协作 MCP、Bot 调度器、插件宿主 |
| 登录、配置和迁移 | `Account / Onboarding / Settings / Import / Updates` | 平台服务、账号与提供商、Storage、导入服务、更新服务 |

## 3. 状态模型与会话所有权

[Project.cs](../src/Octopus.Core/Projects/Project.cs) 是理解工作台的起点。一个项目可以同时持有多个工作区和多种标签。工作区与标签都保存在项目中，标签通过可选的 `WorkspaceId` 指向工作区。

```mermaid
erDiagram
  Project ||--o{ ProjectWorkspace : Workspaces
  Project ||--o{ ProjectItem : Items
  ProjectWorkspace o|--o{ ProjectItem : WorkspaceId
  ProjectItem ||--o| AgentLaunchOptions : Launch
  ProjectItem ||--o{ AgentSessionSegment : AgentSegments
  Project ||--o{ DeviceRepoBinding : DeviceRepos
  Project ||--o{ ProjectRunConfiguration : RunConfigurations
  Project ||--o{ TunnelSpec : Tunnels
```

- `ProjectItem.Kind` 有 Terminal、Agent、File、Plugin、WebPreview 五类。Agent 项额外保存 `AgentId`、`Surface`、启动参数和 `AcpSessionId`。同一个 Agent 可有多个标签。
- `Item.Id` 定位工作台中的会话项，`AcpSessionId` 定位 Agent 侧可恢复的会话。换 Agent 时，`AgentSessionSegment` 可以分别记录后端、模型和会话 ID。恢复布局、恢复模型上下文、重新连接运行进程是三个独立步骤。
- [ProjectService](../src/Octopus.Runtime/Projects/ProjectService.cs) 管理项目与项的变更。[IRuntimeSessionHost](../src/Octopus.Runtime/Common/IRuntimeSessionHost.cs) 负责定位、释放和交接运行中的会话。同一文件中的 `IAgentConversationTarget` 供渠道、调度器和协作模块发起回合、获取待审批项和进展。
- 桌面通过 [AwDesktopSessionHost](../src/Octopus.App/Runtime/AwDesktopSessionHost.cs) 包装 [HeadlessSessionHost](../src/Octopus.Runtime/Headless/HeadlessSessionHost.cs)。远端访问可通过 [AwDesktopConversationHost](../src/Octopus.App/Remote/AwDesktopConversationHost.cs) 复用打开的桌面对话。桌面打开已在无界面运行的项时，也能通过 `AwHeadlessConversationAdapter` 接入。需要转移所有权时，应先释放空闲持有者，运行中的回合可以返回 `Busy`。

## 4. Agent 的完整调用链

### 4.1 发现、选择和启动

[AgentCatalog](../src/Octopus.Agents/AgentCatalog.cs) 按 `BuiltInOrder` 加载嵌入式 JSON，再合并用户配置和扩展来源。[AgentScanner](../src/Octopus.Agents/AgentScanner.cs) 发现可执行文件与版本。[EngineCatalog](../src/Octopus.Agents/Engine/EngineCatalog.cs) 把 Agent、订阅账号或托管提供商、模型和推理强度组织成选择树。三者分别回答“认识谁”“当前机器装了谁”“此处能选谁”。

本次按 [Catalog](../src/Octopus.Agents/Catalog) 的 `acp.mode` 分组，与固定顺序表核对共 **64** 个定义。此处统计能力声明，实际可用数还取决于安装、版本、配置和执行环境。

| 入口 | 数量 | 示例 | 协作方式 |
|---|---:|---|---|
| 原生 ACP | 32 | Gemini、Grok、OpenCode | 直接启动具有 ACP 能力的 Agent |
| 适配器 ACP | 19 | Claude、Codex、Amp | 由适配器提供协议入口，可能需要安装或下载 |
| 只声明终端能力 | 13 | Aider、Continue、OpenClaw | 通过终端运行 CLI |

[默认设置](../src/Octopus.Core/Settings/AppSettingsModel.cs) 选择 GUI。[AgentSurfaceResolver](../src/Octopus.Core/Agents/AgentAcpDefinition.cs) 先检查 ACP 能力和可用性，再看显式选择、Agent 配置与全局默认值。缺少能力时返回终端。部分要求指定界面的调用方还会明确拒绝不匹配的结果。

### 4.2 GUI 的信息流和审批流

```mermaid
sequenceDiagram
  actor User as 用户
  participant UI as 桌面控制器或无界面会话
  participant F as 启动解析与会话工厂
  participant S as IAcpSession
  participant A as 外部 Agent
  User->>UI: 选择 Agent、后端、模型和目录
  UI->>F: ResolveAsync 并传入会话回调
  F-->>UI: 返回进程或网络会话
  UI->>S: 订阅事件并 StartAsync
  S->>A: initialize，创建或恢复会话
  A-->>S: 会话 ID 和能力
  UI->>S: PromptAsync
  S->>A: session/prompt
  loop 回合内流式更新
    A-->>S: session/update
    S-->>UI: 文本、工具、计划、用量等事件
  end
  opt Agent 请求执行许可
    A->>S: session/request_permission
    alt 策略可以决定
      S-->>A: 返回允许或拒绝选项
    else 需要交互
      S->>UI: OnPermissionRequest
      UI->>User: 展示操作和选项
      User-->>UI: 选择或取消
      UI-->>S: 选项 ID 或空值
      S-->>A: selected 或 cancelled
    end
  end
  A-->>S: 回合结束原因和可选用量
  S-->>UI: AcpPromptResult
```

两条路径在 [IAcpSession](../src/Octopus.Acp/Process/AcpSessionHost.cs) 汇合。

1. 桌面由 [AwAcpSessionController](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.cs) 管理连接、发送、取消、选项和重连。[AwAcpAgentTransport](../src/Octopus.App/AgentGui/Live/IAwAgentTransport.cs) 调用启动解析器和会话工厂。[AwAgentTurnBridge](../src/Octopus.App/AgentGui/Live/AwAgentTurnBridge.cs) 合并增量、调度界面更新、维护工具与审批卡。
2. [HeadlessAcpConversation](../src/Octopus.Runtime/Headless/HeadlessAcpConversation.cs) 直接调用解析器和工厂，把更新转为对话条目、快照、待审批项和增量。桌面附着视图、远端客户端和手机可以消费这些状态。
3. [AcpLaunchResolver](../src/Octopus.Acp/Process/AcpLaunchResolver.cs) 解析可执行文件、参数、环境、权限策略、方言或网络端点。`AcpProcessSessionFactory` 创建 `AcpProcessSession` 或 `AcpRemoteSession`。底层支持 stdio 上的 NDJSON、WebSocket 和 Streamable HTTP。
4. [AcpSessionRuntime](../src/Octopus.Acp/Protocol/AcpSessionRuntime.cs) 处理协议状态、请求、通知和回放。`Dialects` 适配各家差异。[AcpPermissionCoordinator](../src/Octopus.Acp/Client/AcpPermissionCoordinator.cs) 根据权限模式和请求种类选择允许或拒绝。要求人工确认的请求保留交互路径，缺少处理回调时取消。桌面桥还可执行插件中间件。
5. **审批有边界。** 外部 Agent 主动发来的权限请求才进入上述流程。可选的客户端文件与终端回调由 `Acp/Client` 处理。外部进程自行执行的任意系统调用无法单靠审批卡约束，隔离能力取决于实际执行环境。

### 4.3 终端与信号

[ItemLaunchService](../src/Octopus.Runtime/Projects/ItemLaunchService.cs) 结合目录、账号、后端、恢复信息、MCP、信号和沙箱规划启动。`AgentCommandCompiler` 生成 CLI 调用，`TerminalLaunchPlanner` 生成终端启动规格。连接来自 MiniPty、沙箱或远端。终端控件消费输出并回传按键、粘贴与尺寸变化。

支持钩子的 Agent 还有一条旁路。`SignalAttachPlanner` 配置钩子或状态行，`octopus-signal` 将事件送到 `SignalHub`，用于活动与会话追踪。终端本身主要传输字节，不能假设所有 CLI 都会提供结构化工具事件和统一审批。

## 5. 跨模块能力与数据边界

| 能力 | 主要链路 | 设计含义 |
|---|---|---|
| 模型与凭据 | [AgentBackendResolver](../src/Octopus.Agents/Providers/AgentBackendResolver.cs) 解析账号或提供商，`ProviderMaterializer` 转成客户端配置，部分路径使用 `ProviderGateway` 的会话租约 | 模型调用可以发生在外部 Agent 或宿主。提供商元数据与 `ISecretStore` 中的凭据分开保存 |
| 编辑器 AI | [IInlineAiClient](../src/Octopus.Agents/Providers/IInlineAiClient.cs) 提供改写、解释、补全、当前文件聊天和提示词增强 | 宿主有直接流式调用模型的基础。该接口没有编码 Agent 所需的完整工具调度与审批契约 |
| 历史与活动 | `Agents/Sessions` 读取特定 Agent 的历史，GUI 还可调用 `session/list`。`Runtime/Activity` 维护活动、子任务、遥测和生命周期 | 项目 JSON、Agent 原生历史、运行时快照和统计库用途不同。仅保存标签无法重建完整上下文 |
| 协作与自动化 | [Collab](../src/Octopus.Runtime/Collab) 提供 MCP、会话和设备分派。[Bots](../src/Octopus.Runtime/Bots) 管理渠道、群组、计划、跨主机委派及审批桥 | 多种输入可驱动共享会话目标。ACP 负责宿主与 Agent 对话，MCP 负责 Agent 发现和调用工具 |
| 设备访问 | `RemoteHostClient` ↔ 设备安全通道 ↔ `RemoteHostService` → [IHostWorkspace](../src/Octopus.Remote.Host/IHostWorkspace.cs) → [HeadlessHostWorkspace](../src/Octopus.Runtime/Headless/HeadlessHostWorkspace.cs) | 连接层负责身份、端到端加密和消息传输。主机侧校验访问范围并操作本地资源。Relay 转发加密载荷 |
| 工作区与隔离 | `ProjectService`、`GitService.Worktrees`、`Runtime/Workspaces`、`SandboxManager`、`TunnelService` | worktree 分离代码目录，沙箱约束执行环境，隧道转发端口。三者解决不同问题 |

## 6. 扩展时先看哪里

| 想做的改动 | 首先核查 | 验证重点 |
|---|---|---|
| 增加一种外部 Agent | `Agents/Catalog`、`AgentCatalog`、`AgentDefinition`、`Acp/Dialects`、图标和别名 | 目录顺序、扫描、GUI 与终端可用性、权限模式和历史 |
| 增加一种会话执行方式 | `AcpLaunchResolver`、`IAcpSessionFactory`、桌面与无界面两个调用方 | 初始化、事件顺序、取消、待审批清理、重连和所有权交接 |
| 增加跨设备功能 | `Remote/Protocol`、`Remote.Host`、`Remote.Client`、`Runtime/Remote` 和移动视图模型 | 旧客户端兼容、主机授权、断线恢复。共享协议变更应与相关仓库协调 |
| 修改桌面交互 | `App` 的功能目录、状态类、`AwWorkbenchRuntime` 和本地化资源 | 主线程调度、中文与英文资源、无界面 UI 测试及实际渲染 |
| 引入新的运行库 | `Directory.Packages.props`、项目引用和各入口发布配置 | 保持 Runtime 无 UI 依赖。检查裁剪、源生成 JSON 和指定 RID 的 Release NativeAOT 发布 |

这套架构的复用价值集中在**工作区、会话契约和多端状态投影**。维护成本主要来自桌面与无界面分别编排会话、多个入口各自筛选 Agent，以及外部 CLI 的能力差异。判断一项功能是否完成，应同时核对入口可见性、执行端行为、回放与审批结果。
