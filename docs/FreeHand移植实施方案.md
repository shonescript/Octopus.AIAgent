# FreeHand 移植实施方案

> 2026-12-27 · 方案 B · Octopus `22541249`、ShoneCode `7746579`。这是独立学习分支的桌面开发设计，代码签名和新增路径为建议。已有架构见 [Octopus 系统架构](ocopus系统架构.md)。

### P5 实现与验收入口（2026-12-28）

P0–P5 已实现。打开本机项目或 worktree，选择 FreeHand、已启用的 OpenAI Responses 或 Chat Completions 供应商及模型。可以填写 API 根地址，也可以填写与所选协议匹配的完整地址。只允许 HTTPS 或本机回环 HTTP。Windows 使用 Git Bash，Linux 和 macOS 使用 bash。缺少 Bash 时仍可对话，下一回合会重新检测。

- **后台执行**　可要求模型使用 `background=true`。授权卡显示后台标识、目录和超时。工具步骤中的任务 ID 表示启动成功，最终结果见输入框上方的「后台终端」。展开命令行可查看输出、复制日志或单独终止任务。正常结束回合后，任务仍可运行和接收输出，期间不会空闲挂起。后续回合不会自动收到后台输出。
- **停止与关闭**　停止当前回合会结束本回合启动的任务，保留先前回合的任务。关闭 FreeHand 顶部标签、清空对话或切换历史会话都会停止原会话的所有任务并关闭日志。立即从侧栏重开同一标签时，会等待上一次关闭完成。重启时仅回放任务结果，缺少最终记录时显示「已中断，结果未知」，不会按旧 PID 操作进程。
- **任务日志**　位于应用数据目录的 `freehand/v1/<项目 ID>/<会话 ID>/jobs/<任务 ID>.log`。按行排除常见凭据，单文件上限 1 MiB，托盘显示最近的部分输出。打开会话及后续启动任务时检查本会话日志，新建会话时也检查同项目已关闭的会话，清理修改时间超过 7 天的任务日志。历史与审批记录独立保留。脱敏不能识别所有私人信息，仍应避免将敏感内容写入命令和输出。
- **兼容性**　保留 P4 的 Responses 会话。变更供应商、API 地址或协议后，请新建对话，历史不会跨端点共享。两种协议都已用本机模拟 SSE 服务及 Windows Git Bash 验证。

**快速验收**　在「每次询问」模式发送下面的提示。核对审批卡后允许本次，展开「后台终端」查看 `ready`。再发一条普通消息，确认任务仍在运行。点击「终止」后重开会话，应看到「已停止」和原有日志，且不会重新执行或弹出审批。

> 请用 Bash 工具执行 `echo ready && sleep 60 && echo done`，设置 `background=true`。启动后只回复任务 ID，不要等待结束。

### P3、P4 联合验收说明（2026-12-28）

- **权限**　新建对话默认每次询问。每条命令只能允许本次或拒绝本次。完全访问仍受插件拒绝和强制询问约束。Bash 以当前用户权限执行，未启用沙箱。审批记录写入失败会阻止命令启动。
- **重开**　从标签右上角的历史列表选择同一项目、工作区和供应商的会话。切换供应商会新建对话。关闭“重启恢复”后，历史仍可手动打开。清空对话会生成新会话 ID。已打开的会话优先聚焦原标签。
- **上下文**　模型只读取 `model/transcript.json` 中的会话内容。删除旧内容后，历史仍能显示原文、工具结果和审批来源。重启时若上下文损坏，可查看历史并点击“恢复备份”使用 `model/last-good.json`，或新建会话。P2 仅保存模型上下文，缺少归属元数据和日志，不能直接按 P4 会话恢复。
- **验收入口**　[核心测试](../tests/Octopus.FreeHand.Tests/) 覆盖模型请求、编辑、存储和进程生命周期。[桌面执行测试](../tests/Octopus.App.Tests/FreeHandExecutionTests.cs) 验证审批与恢复，[后台任务测试](../tests/Octopus.App.Tests/FreeHandExecutionTests.Background.cs) 覆盖按任务停止、跨回合取消、工作区隔离、关闭和空闲恢复，[桌面会话测试](../tests/Octopus.App.Tests/FreeHandDesktopTests.cs) 覆盖两种模型协议、重启开关及多标签聚焦。

## 1. 目标与实施决策

**将 FreeHand 的模型调用、工具循环、会话和审批编排放进 Octopus 桌面进程。** 用户从现有启动器选择 FreeHand、提供商、模型和权限，在原有标签中对话、查看工具输出、停止和恢复。桌面直接调用模型 API。只有 Bash 工具需要创建本地命令进程，无需安装 FreeHand CLI、启动 ACP 服务或监听端口。

| 已确认的原则 | 本方案的落实方式 |
|---|---|
| 每次询问和 Full Access | 与 Octopus 共用 `default`、`full` 两个权限值。逐次模式下每一条有效 Bash 调用都要单独决定。Full Access 下普通命令自动通过，保留已有插件拒绝和强制询问能力。移除 ShoneCode 的首次批准后持续授权 |
| 模型自主管理上下文 | 保留可编辑的模型 transcript。对话时间线和审批记录由宿主分别写入。上下文改写不删除历史，恢复历史不反向覆盖上下文 |
| 个人桌面、JIT | 面向 .NET 11 常规桌面构建。沿用 ShoneCode 的 Microsoft Agent Framework 和 Microsoft.Extensions.AI。不以裁剪、NativeAOT、安装包、签名或发布为交付条件 |

**建议范围。** 先在当前 Windows 环境使用 Git Bash 验收，保留 Linux/macOS 的 bash 实现入口。支持本机项目和本机 Git worktree、多个并行标签、托管 API 提供商、文本与文件路径、前后台 Bash、用量、停止和重启恢复。首版不接 CLI、云主机、手机、远程设备、SSH、沙箱、Bot、定时任务或跨 Agent 接力。跨 Agent 切换建议先打开新标签，避免把一个 Agent 的上下文交给另一个。MCP、图片/音频、Fork 和编辑后重试暂不声明支持。

### 1.1 为什么在桌面工厂分流

两条已核实的调用链决定了改动范围。

- [AwAcpSessionController.StartCoreAsync](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.cs) 先执行 `PrepareBackendBeforeConnectAsync`，再调用 `_transportFactory.Create(State.AgentId)`，随后订阅事件、开启历史回放并调用 `StartAsync`。因此要同时调整**后端准备**与**会话创建**。
- [AwAcpAgentTransport](../src/Octopus.App/AgentGui/Live/IAwAgentTransport.cs) 已有接受 `Func<AwAgentTransportStartRequest, AcpSessionCallbacks, CancellationToken, Task<IAcpSession>>` 的构造函数。这个分支不走安装扫描、外部启动计划、子进程和 JSON-RPC。它仍会负责事件转发、启动、取消和释放。

因此保留 [IAcpSession](../src/Octopus.Acp/Process/AcpSessionHost.cs) 作为桌面兼容契约，把分流放在 `IAwAgentTransportFactory`，不扩展共享 `AcpLaunchPlan` 和 `IAcpSessionFactory`。这比前次面向多宿主的 B 方案少一层改造。`AcpRuntimeEvent` 在本方案里是内存对象。

```mermaid
flowchart TB
  UI["启动器、Composer、时间线"] --> W["AwWorkbenchRuntime"]
  W --> C["AwAcpSessionController"]
  C --> F["桌面会话工厂按 Agent ID 分流"]
  F -->|其他 Agent| E["原 AwAcpAgentTransportFactory"]
  E --> P["AcpLaunchResolver 和外部会话"]
  F -->|freehand| T["AwAcpAgentTransport 自定义工厂"]
  T --> S["FreeHandSession 实现 IAcpSession"]
  S --> L["FreeHandLoop"]
  L --> M["IChatClient 和模型 API"]
  L --> X["模型上下文"]
  L --> H["宿主的工具请求接口"]
  H --> G["桌面权限判断与审批卡"]
  G -->|返回决定| H
  H -->|允许时执行| B["本地 Bash"]
  S --> J["界面历史和审批日志"]
  S -.->|AcpRuntimeEvent| C
  C --> R["AwAgentTurnBridge"]
  R --> UI
```

## 2. 项目结构与依赖

> **后续目录调整**　以下保留 FreeHand P5 的原始设计。接入 [AIAgent](AIAgent移植实施方案.md) 后，[FreeHand 入口](../src/Octopus.FreeHand/FreeHandLoop.cs) 和历史格式保持兼容。模型、命令、上下文和会话已提取到 [Octopus.InProcessAgents](../src/Octopus.InProcessAgents/)，桌面适配见 [AgentGui/InProcess](../src/Octopus.App/AgentGui/InProcess/) 和 [AwWorkbenchRuntime.InProcess.cs](../src/Octopus.App/Runtime/AwWorkbenchRuntime.InProcess.cs)。

只新增一个无 UI 的生产库和一个对应测试项目。桌面侧增加一组薄适配类。**依赖方向为 App → FreeHand，App → Acp**。FreeHand 不依赖 App、Acp、Runtime 或 AwAUI。平台定位通过已有 Platform 抽象或注入路径完成。模型 SDK 的类型尽量限制在新库内部。

```text
src/
  Octopus.FreeHand/                         新增，net11.0，普通 JIT 类库
    Octopus.FreeHand.csproj
    Contracts.cs                           会话标识、输入、工具、结果、回调
    FreeHandLoop.cs                        流式生成、工具轮次、上下文提交
    Model/ChatClientFactory.cs             按协议创建客户端、验证流
    Model/StreamMapper.cs                  文本、调用、用量转换
    Context/FreeHandTranscript.cs          模型可编辑内容、校验与替换
    Sessions/FreeHandSessionStore.cs       会话目录、锁、元数据、恢复
    Sessions/FreeHandJournal.cs            展示历史与审批日志两个写入端
    Shell/FreeHandShell.cs                 进程、输出、超时与取消
    Shell/BackgroundJobRegistry.cs         按会话管理后台任务
  Octopus.App/
    AgentGui/FreeHand/
      DesktopAgentCatalog.cs               仅工作台可见的目录视图
      FreeHandDefinition.cs                固定 ID 和界面能力
      FreeHandBackendResolver.cs           提供商、模型与密钥读取
      FreeHandSessionFactory.cs            创建未启动的进程内会话
      FreeHandSession.cs                   IAcpSession、回合和释放
      FreeHandEventMapper.cs               实时与回放共用的事件映射
      FreeHandApprovalBridge.cs            权限快照、审批、结果归因
    Runtime/AwWorkbenchRuntime.FreeHand.cs  桌面入口校验、选择器与后端准备
tests/
  Octopus.FreeHand.Tests/                  模型流、上下文、命令和恢复
  Octopus.App.Tests/                       增加桌面接入及回归用例
```

### 2.1 依赖与运行方式

1. 在 [Octopus.slnx](../Octopus.slnx) 增加上述两个项目。只给 [Octopus.App.csproj](../src/Octopus.App/Octopus.App.csproj) 增加 FreeHand 引用。不要引用 `E:\ShoneCode` 的项目或产物，移植后的代码应能单独编译。移动解决方案不变。
2. 在 [Directory.Packages.props](../Directory.Packages.props) 集中加入 `Microsoft.Agents.AI` 1.29.0、`Microsoft.Extensions.AI` 与 `Microsoft.Extensions.AI.OpenAI` 11.0.1，初值与 [ShoneCode](../../ShoneCode/Directory.Packages.props) 对齐。新库只引用这三项，核对 OpenAI SDK 的传递版本。FreeHand 用的是 `ChatClientAgent`，不需要 Harness、Copilot、PDF 或 ShoneCode 的 UI 包。
3. 当前实测 MSBuild 属性表明，`Release` 不指定 RID 时 App 的 `PublishAot`、`PublishTrimmed` 均未设置，加 `-r win-x64` 时两者均为 `true`。本分支正常用 `dotnet build` 和 `dotnet run`，无需 RID。新库不设 `IsAotCompatible=true`。保留现有外部库的编译设置。若希望本分支指定 RID 时也默认 JIT，将 App 中整段 Release + RID 的 AOT 属性组改为显式启用时才生效，勿只改其中一个属性而保留禁用堆栈等优化。
4. 仍遵守仓库的可空性、警告和依赖管理规则。持久化记录采用明确 DTO 与源生成 JSON。工具绑定可使用 JIT 下的 `AIFunctionFactory.Create`。不额外安排 AOT 验证阶段。

### 2.2 从 ShoneCode 迁移的代码

以下源文件相对 `E:\ShoneCode\src`。跨仓库链接按两个仓库同级放置编写。

| 源文件 | 保留 | 改写或删除 |
|---|---|---|
| [FreeHandAgentAdapter.cs](../../ShoneCode/src/ShoneCode.Runtime/FreeHandAgentAdapter.cs) | `RunLoopAsync`、`UseProvidedChatClientAsIs=true`、手动串行处理多条工具调用、项目指引、每轮重新构造消息 | 去掉 `IBashAgentAdapter` 和长期持有密钥的构造参数。拆成循环、宿主回调与命令执行器。改写“首次批准后自动执行”的提示词 |
| [ChatClientFactory.cs](../../ShoneCode/src/ShoneCode.Runtime/ChatClientFactory.cs) 与 [StreamMapper.cs](../../ShoneCode/src/ShoneCode.Runtime/StreamMapper.cs) | HTTPS/本地回环检查、完整流结束校验、调用 ID 去重、用量、错误脱敏 | 删除其他模式的 `WorkspaceTools.Parse` 分支。按提供商协议选择 API。校验器按用户回合创建，避免跨回合残留调用 ID、字符配额 |
| [FreeHandTranscript.cs](../../ShoneCode/src/ShoneCode.Runtime/FreeHandTranscript.cs) | 工具调用与结果配对、跳过 system 计量消息、每轮读回模型编辑、临时文件替换 | 去掉 `HistoryCount`、`receipts` 和 `run.History.Skip(...)`。增加版本、恢复副本、大小限制和独立会话锁 |
| [FreeHandShell.cs](../../ShoneCode/src/ShoneCode.Runtime/FreeHandShell.cs) | Bash 路径转换、无登录配置、并行排空输出、超时、进程树取消、后台日志 | 把 Windows Git Bash 查找移入 Platform.Windows。返回结构化结果。后台任务从单次运行提升到会话注册表 |
| [RunEvents.cs](../../ShoneCode/src/ShoneCode.Core/RunEvents.cs)、[RunCoordinator.cs](../../ShoneCode/src/ShoneCode.Core/RunCoordinator.cs)、[ApprovalGate.cs](../../ShoneCode/src/ShoneCode.Core/ApprovalGate.cs) | 工具请求不可变、运行和调用标识、串行化、取消及过期检查的语义 | 不整搬单一 `_active`、轮询事件队列、`_bashAccess`、布尔 `Decide` 和第二套审批弹窗。由桌面控制器、FreeHandSession 与现有审批桥分担 |
| [ConversationPanel.cs](../../ShoneCode/src/ShoneCode.Desktop/ConversationPanel.cs) 与 [Conversation.cs](../../ShoneCode/src/ShoneCode.Core/Conversation.cs) | 对照路径选择、事件顺序和历史行为 | 不复制窗口、偏好设置、文件候选变更和 DocumentStore。FreeHand 通过 Bash 直接操作磁盘 |

## 3. 目录、启动与后端

### 3.1 注册范围

建议将 `DesktopAgentCatalog : IAgentCatalog` 作为独立具体类型注册，构造参数为原始 `IAgentCatalog`。仅在 [AwAppRegistration.CreateWorkbenchRuntime](../src/Octopus.App/Composition/AwAppRegistration.cs) 将它传给工作台，保留共享 DI 中原目录。启动器已通过 `Runtime.AgentCatalog` 把目录传给面板。包装器合并 `Definitions`，实现 `Find`、`FindBuiltIn`、`Reload` 和 `Changed`，随底层重载重建快照。释放时退订事件。

- 固定 `freehand` 为桌面保留 ID，大小写不敏感。包装器检测用户/插件同名冲突并明确提示，不能让用户 JSON、同名命令或插件定义覆盖内置实现。工厂除检查 ID，还要求来自桌面创建流程的有效绑定。
- 定义的 `Acp` 非空以复用 `SupportsAcp` 和 GUI 契约。`Capabilities.Permission.Modes` 与 `Acp.PermissionModes` 都只列 `default`、`full`，默认 `default`。设置 `ClientApproval`、自定义模型选择、支持的提供商协议。`Capabilities.Model` 与 `Capabilities.Prompt` 需要显式提供，面板据此显示模型与首条提示输入框。无检测命令、安装提示、登录、CLI 参数、原生 MCP 或模型探测进程。
- 共享的 [AgentCatalog](../src/Octopus.Agents/AgentCatalog.cs) 保持 64 项。桌面在没有其他自定义项时显示 65 个定义。使用 `Common/Icons/AgentIcon.cs` 的字母图标作为首版标识。由桌面单独显示“内置 · 进程内”，不纳入 CLI 扫描、安装更新、协作别名或移动端资源。
- 仅改目录不够。`OctopusAwShell.BuildLauncherAgents` 会排除未安装且无命令覆盖的定义。`AwWorkbenchRuntime.SelectAvailableAcpEngines`、引擎刷新、面板及快捷预设各有筛选。统一调用新增的 `CanUseFreeHand`。缺模型时允许打开配置，缺 Bash 时允许纯文本对话并明确工具不可用。

### 3.2 执行位置及入口

`CanUseFreeHand` 接收项目、工作区、工作目录、入口类型和请求界面，返回可用性与本地化原因。允许本机普通桌面 GUI，解析实际 worktree 的根目录。校验项目、工作区与目录仍存在、未转到其他设备、未启用隔离运行，也未要求不支持的团队强制后端。启动器用于提前提示，真正创建会话前再次从 `IProjectService` 按项检查。

在 `OpenAgentTab` 的远端分支之前拦截不支持的目标，在 `OpenAgentTerminalTab` 禁止回退到普通终端。排除远端列表回退、Bot、协作注册、插件自动启动和无人值守发送。桌面还可被远端直接附着，需在 `AwDesktopConversationHost` 查找已有控制器时排除 FreeHand。拒绝时不在本机代为执行。现有外部 Agent 继续沿原逻辑运行。

### 3.3 提供商和模型

[ModelProviderService.ListCompatibleProviders](../src/Octopus.Agents/Providers/ModelProviderService.cs) 调用 [ManagedClientConfiguration.Supports](../src/Octopus.Agents/Providers/Clients/ManagedClientConfiguration.cs)，后者还检查外部 CLI 的配置策略。只填协议列表会漏掉提供商。[EngineRules.BuildBackends](../src/Octopus.Agents/Engine/EngineRules.cs) 和启动面板还可能插入隐含的默认订阅账号。

1. 新增桌面专用后端解析器。用 `IModelProviderService.ListProviders()` 筛出已启用、协议为 `OpenAIChat` 或 `OpenAIResponses` 的记录，沿用 `AgentBackendRefs.Provider(id)`、`TryParseProvider` 和 `EngineRules.ProviderModels`。启动面板、对话内引擎选择和刷新共用同一结果。只显示提供商，排除隐含账号、隧道和接管模式。
2. 选择优先级为本次明确选择、当前项、项目、FreeHand 配置。没有有效配置时提示用户选择。已指定的提供商被删除或禁用时停止并提示，避免将上下文发往另一服务。现有团队策略不允许个人提供商时明确禁用。
3. 在 `PrepareAgentControllerBackendAsync` 和显式切换路径调用专用解析器。跳过外部 `ProviderMaterializer`、`TrySwitchProvider` 环境热切换和 CLI 账号回退。仅携带 `BackendRef`、协议、模型和显示名，清空遗留的命令参数、环境、前缀与租约。执行回合前再验证提供商并通过 `ReadSecretAsync` 取密钥，创建客户端后不向界面、命令、日志或项目文件传递密钥。
4. `OpenAIChat` 使用 Chat Completions，`OpenAIResponses` 使用 Responses。原版按官方 URL 精确匹配选择的逻辑不适用于自定义兼容端点。首阶段先验证 Chat，再验证 Responses，未通过的协议不在选择器开放。若远端模型服务需要保留服务端状态，验证请求不会自动引用已被本地 transcript 删除的消息。

### 3.4 启动失败如何处理

| 场景 | 桌面行为 | 允许的后续操作 |
|---|---|---|
| 缺少可用模型或提供商 | 显示“选择模型”或打开现有提供商设置，禁用发送 | 保存配置后刷新，无需重启或重新扫描 CLI |
| 非回环端点缺少凭据、认证失败 | 显示脱敏错误，保留草稿或失败回合 | 修正凭据后由用户重试，不自动换提供商 |
| 未找到 Bash | 标明工具不可用，纯文本会话不向模型声明 bash 工具 | 重新检测后在下一回合启用工具 |
| 执行位置不受支持 | 在创建项目项之前阻止启动，已恢复的项仅显示原因 | 回到真实本机工作区后重新打开 |
| 会话已占用或上下文损坏 | 保留现有磁盘内容与可读时间线 | 定位活动标签、选择有效备份或另建会话 |

## 4. 核心接口与桌面适配

### 4.1 新库契约草案

下面是建议签名，省略命名空间和具体实现。`IFreeHandLoop` 每个用户回合运行一次，一个回合可包含多轮模型请求。通过宿主回调请求工具，模型循环不持有绕过审批直接执行 Bash 的引用。

```csharp
public sealed record FreeHandTurn(
    string SessionId, Guid TurnId, string Model, string WirePrompt,
    IReadOnlyList<string> SelectedPaths);

public sealed record BashRequest(
    Guid TurnId, string CallId, string Command, string Description,
    int TimeoutSeconds, bool Background);

public enum BashStatus
{
    Completed, Failed, Denied, TimedOut, BackgroundStarted
}

public sealed record BashResult(
    BashStatus Status, int? ExitCode, string Output, bool Truncated,
    string? JobId = null);

public sealed record TurnUsage(long Input, long Output, long CachedInput);

public interface IFreeHandTurnHost
{
    ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken);
    Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken);
}

public interface IFreeHandLoop
{
    Task<TurnUsage> RunAsync(
        FreeHandTurn turn, IFreeHandTurnHost host, CancellationToken cancellationToken);
}
```

- `FreeHandLoop` 构造时注入本次的模型客户端、当前会话上下文和时间源。模型客户端由工厂创建并在回合结束后释放。`WriteTextAsync` 使用当前回合固定的宿主实例，不能写入旧连接。
- `FreeHandSession` 是会话所有者。每回合创建一个实现 `IFreeHandTurnHost` 的对象，封装回合 ID、工具 ID 集合、串行门、审批桥和命令执行器。工作目录从不可变会话绑定取得，不接受模型提供新的执行根。
- `IFreeHandShell.RunAsync` 接收已批准的命令、运行目录、后台任务注册表和取消令牌。前台返回退出码及限定长度的输出，后台返回任务标识。主动取消抛出 `OperationCanceledException`，超时则返回可辨认的结果。模型看到的工具结果由宿主格式化，界面不靠解析字符串识别成败。
- `IFreeHandSessionStore` 提供创建、独占打开、列表和读取历史。打开返回可异步释放的 `FreeHandSessionLease`，持有会话锁、上下文和日志写入器。只有持有租约的实例可以执行或写入。列表可读元数据，无需启动模型或占用会话。

### 4.2 桌面绑定

在 [IAwAgentTransport.cs](../src/Octopus.App/AgentGui/Live/IAwAgentTransport.cs) 的 `AwAgentTransportStartRequest` **记录体内追加可选 internal 属性**，不修改现有位置构造参数。下列类型均在 App 内部。

```csharp
internal sealed record FreeHandBinding(
    string ProjectId, string? WorkspaceId, string ItemId,
    string BackendRef, FreeHandApprovalBridge Approval);

internal sealed record FreeHandSubmission(
    Guid TurnId, string VisibleText, string WirePrompt,
    IReadOnlyList<string> SelectedPaths);

internal interface IFreeHandPromptSession
{
    Task<AcpPromptResult> SubmitAsync(
        FreeHandSubmission submission, Action? onPromptWritten,
        CancellationToken cancellationToken);
}
```

1. `AwWorkbenchRuntime` 提供项目和项标识。`StartCoreAsync` 在完成后端准备后把 `FreeHandBinding` 写入请求的 `FreeHand` 属性，其他会话保持 `null`。工作目录、恢复 ID、起始模型与权限沿用已有请求字段。绑定只活在内存，不序列化审批对象。
2. `AwAppRegistration` 将原 `AwAcpAgentTransportFactory` 注册为具体服务。新增桌面路由工厂实现 `IAwAgentTransportFactory`，普通 ID 委托原工厂。FreeHand 分支返回 `new AwAcpAgentTransport(freeHandFactory.CreateAsync)`。`CreateAsync` 只构造 `IAcpSession`，由包装器完成订阅后启动，避免过早发出历史事件或重复启动。
3. 控制器对 FreeHand 不组装协作、Bot、用户 MCP 和外部命令环境。自定义包装器仍会运行 `ApplyResolvedMcpServers`，因此两处都保持空列表，能力中不声明 MCP、客户端文件或终端支持。
4. `SendPromptCoreAsync` 已经分出 `visibleText` 和 `wirePrompt`，但现有 `PromptAsync` 只传后者。给 `AwAcpAgentTransport` 加内部 `SubmitFreeHandAsync`，验证当前 `_session is IFreeHandPromptSession` 后转交。控制器在 FreeHand 分支构造上述 `FreeHandSubmission`，沿用同一 `onPromptWritten` 和回合取消令牌。普通 ACP 分支完全不变。不要用共享的“下一条提示词”字段或把界面文本编码进模型提示词。
5. `FreeHandSession` 同时实现 `IAcpSession` 和 `IFreeHandPromptSession`。接口要求的 `PromptAsync` 与 `PromptWithSubmissionCallbackAsync` 对纯文本请求可用相同文本填入两个字段，最终只进一个 `SubmitAsync`。桌面实际发送必须走双文本入口，并验证其调用来源。缺少桌面绑定时拒绝启动。

### 4.3 IAcpSession 实现表

| 成员 | FreeHand 约定 |
|---|---|
| `Initialized / Dialect / SourceLabel` | 使用 `GenericAcpDialect.Instance` 和兼容的协议版本。来源标记为内置。只在实现后声明 `LoadSession`、`SupportsList` 等能力。无需伪造一次 RPC 握手 |
| `StartAsync` | 校验工作目录、恢复 ID 与模型，取得独占租约，返回 `AcpSessionStartResult`。新建用 `Kind="new"`，恢复用 `"load"`。恢复失败明确报错，禁止悄悄开新会话 |
| `EventReceived` | 顺序发送既有事件族，填入稳定的 `SessionId`。只在历史加载时置 `IsReplay=true`。不得在锁内执行界面回调 |
| `Models / SetModelAsync` | 列出当前提供商可用模型。空闲时校验后切换，下一回合新建客户端。忙时拒绝或延迟，不打断已发出的请求 |
| `Modes / ConfigOptions / AvailableCommands` | 不伪造原生模式、斜杠命令或配置项。两档权限归桌面管理，FreeHand 的 `ForwardPermissionToTransportAsync` 直接确认本地更新，无需模拟 `session/set_mode` |
| `CancelAsync / IsAwaitingIdle / WaitForIdleAsync` | 取消请求幂等。清理期间保持等待空闲，完成前不允许队列开始下一个回合 |
| `ListSessionsAsync` | 从本机 FreeHand 元数据按项目和目录筛选，倒序返回 `AcpSessionInfo` 与分页游标。不得在列表中暴露命令输出、密钥或完整上下文 |
| `CloseSessionAsync / DisposeAsync / ProcessExited` | 停止当前回合与本会话任务，释放客户端、写入器和锁，最后完成退出任务。关闭不删除历史。关闭和释放可重复调用 |
| 其他能力 | 不宣告认证、登出、Fork、归档、原生压缩、额外目录等功能。隐藏入口。误调用不支持的写操作时明确报不支持，避免静默成功 |

## 5. 信息流

### 5.1 从输入到回合结束

```mermaid
sequenceDiagram
  actor U as 用户
  participant C as 桌面控制器
  participant S as FreeHandSession
  participant L as FreeHandLoop
  participant M as 模型服务
  participant H as 工具宿主
  participant V as AwAgentTurnBridge
  U->>C: 提示、路径、模型和权限
  C->>C: 预算、排队和发送前插件处理
  C->>V: BeginUserTurn 显示原文
  C->>S: SubmitAsync 原文和模型输入
  S->>S: 固定回合信息并记录接收
  S-->>C: onPromptWritten 一次
  S->>L: 启动回合
  loop 直到无工具调用或停止
    L->>M: 当前有效上下文和工具定义
    M-->>L: 增量文本、调用和用量
    L-->>S: WriteTextAsync
    S-->>C: AcpTextDeltaEvent
    C-->>V: EnqueueEvent
    opt 流完整结束且含工具
      L->>H: 逐条 InvokeBashAsync
      H-->>S: 审批与工具状态
      S-->>C: AcpToolCallEvent
      H-->>L: 结构化结果
      L->>L: 读回有效上下文编辑并追加调用结果
    end
  end
  L-->>S: 回合用量
  S-->>C: AcpPromptResult
  C->>V: EndUserTurn
```

1. 沿用控制器的排队、预算、插件拦截、附件转换和 `Bridge.BeginUserTurn`。仅传用户明确选择的本机文件路径，不自动上传文件内容。检查 `AcpPromptAttachment.Kind`，不支持的图像、音频、内嵌资源在发送前提示。界面保留原文和路径。显式引用的文本可以成为本次输入，但不能把全部旧历史拼回上下文。
2. 接收时固定 `TurnId`、模型、提供商和工作目录，验证空闲与取消状态。先写入待处理回合和用户输入，再调用 `onPromptWritten`。接收前失败不回调，接收后失败不得自动重发。控制器已经管理队列，新库只保证单会话互斥。
3. 每轮从 transcript 生成模型消息。保留 ShoneCode 的项目指引选择顺序和长度限制。模型工具只提供 `bash(command, description, timeout_s, background)`。保留检查流结束原因、函数名和调用 ID 的逻辑。截断、重复 ID、未知工具、无完整参数不得启动命令。校验参数后再进入审批。
4. 同一轮有多个调用时按顺序处理。每个调用完成后持久化结果，下一条等待审批时发生取消也保留已完成的调用对。拒绝以明确的工具结果返回模型，不把拒绝转换成调用重试。命令退出失败允许模型看到受限的错误结果。用户取消则终止回合。
5. 正常结束一次性返回 `AcpPromptResult`。取消抛出带对应令牌的取消异常，控制器分别调用 `EndUserTurn`、`CancelUserTurn` 或 `FailUserTurn`。沿用既有 `BudgetGuard.ReportTurnTokens`，不在适配器重复上报。

### 5.2 事件映射

| 来源 | 传给桌面 | 写入历史的内容 |
|---|---|---|
| 用户提交 | 实时由控制器显示，回放用 `AcpUserMessageEvent` | `VisibleText`、显式路径、时间与回合 ID |
| 文本增量 | `AcpTextDeltaEvent("assistant", delta, messageId)` | 连续文本合并成段，工具边界切换段 ID。定期刷盘，结束时强制刷盘 |
| 工具请求 | `AcpToolCallEvent`，`Name="bash"`、`Kind="execute"`、`Status="pending"` | 命令、目录、超时和后台标记。模型描述只作说明 |
| 命令启动及结束 | 同一个 `ToolCallId` 更新 `in_progress`、`completed` 或 `failed`，填 `Stdout`、`ExitCode`、`IsBackground` | 输出摘要、退出码、截断标志、拒绝或取消原因。原版最多保留 40,000 字符前台输出，首版沿用 |
| 审批 | 走第 6 节的异步请求。回放只显示不可交互的结果 | 展示记录只关联决策 ID，详细决策进入审批日志 |
| 用量 | 每轮累计为本回合 `AcpPromptResult.Usage`。只有已知窗口容量和实际占用时才发 `AcpUsageEvent` | 按输入、输出、缓存命中分列。缓存量不重复加入总量 |
| 后台任务 | 命令启动成功与任务最终退出分别呈现，关联 `JobId`，可复用 `AcpAsyncTaskEvent` | PID 仅供本次显示，跨重启不根据旧 PID 自动重连或终止进程 |

保留原始模型调用 ID 用于 transcript 配对。界面和审批索引使用 `SessionId + TurnId + CallId`，避免不同回合复用 ID 时串卡。控制器已有连接代次和回合序号，适配器也应丢弃旧回合的迟到文本。后台任务使用独立的会话任务通道，不能写入下一轮助手回复。

## 6. 审批流

### 6.1 两档权限的准确含义

| Octopus 选择 | Composer ID | 规范值 | Bash 行为 |
|---|---|---|---|
| 每次询问 | `default` | `PermissionModes.Default` 即 `default` | 每条命令产生独立请求，只显示“允许本次”和“拒绝本次”。同一模型回复中的第二条命令也要另问 |
| Full Access | `bypassPermissions` | `PermissionModes.Full` 即 `full` | 普通命令无需点卡，执行前仍校验参数和取消状态、运行现有插件检查、记录自动决定。明确的插件拒绝或强制询问仍生效 |

转换使用 [NormalizePermissionMode / ToUiPermissionId](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.cs) 和 [AwPermissionStop.For](../src/Octopus.App/AgentGui/AwAgentGuiModels.cs)，不引入第三个 `fullAccess` 字符串。仅接受以上两个规范值，其他旧值回到每次询问。默认新对话采用每次询问，允许沿用 Octopus 已明确配置的 Full。恢复时跟随项目项保存的权限，在界面持续显示危险档位和“Bash 以当前用户权限直接写盘”的说明。权限配置与“某次命令获准”的结果必须分开。

### 6.2 在现有审批桥中作一次决定

[AwAgentTurnBridge.HandlePermissionRequestAsync](../src/Octopus.App/AgentGui/Live/AwAgentTurnBridge.cs) 已有工具中间件、自动策略、审批卡、超时和取消。它会把非空 `WarningMessage` 或 `RequireManualApproval` 当成必须手动确认。**若每次都填写警告字段，Full Access 也会弹卡。** 常驻风险提示放在权限选择器旁，命令、目录和超时放入 `ActionDetail`。Ask 显式要求人工，普通 Full 不设强制人工标志。

现有回调只返回选项 ID，不能可靠区分人工放行和自动放行。建议把该方法的内部决策提取成私有共用方法，外部 ACP 入口保持原签名。FreeHand 入口额外提供权限快照、决策来源与过期信息。`FreeHandApprovalBridge` 作为绑定内的唯一调用方，不再并行调用 `OnPermissionRequest` 或原 ShoneCode 的审批门。

```mermaid
sequenceDiagram
  participant L as 模型循环
  participant H as 回合工具宿主
  participant G as FreeHandApprovalBridge
  participant A as AwAgentTurnBridge
  actor U as 用户
  participant B as Bash
  L->>H: 完整且有唯一 ID 的调用
  H->>H: 校验目录、参数、取消状态
  H->>G: 固定命令和权限版本
  G->>A: 请求决策并检查插件
  alt 插件拒绝
    A-->>G: 拒绝
  else 每次询问或插件要求人工
    A->>U: 完整命令、目录、后台和超时
    U-->>A: 允许本次或拒绝本次
    A-->>G: 选项或取消
  else Full Access
    A-->>G: 自动允许本次
  end
  G-->>H: 决定、来源、请求 ID 和模式版本
  H->>H: 写审批记录并在启动前复核
  alt 有效且允许
    H->>B: 启动一次
    B-->>H: 结果或后台任务 ID
  else 失效或拒绝
    H->>H: 不启动
  end
  H-->>L: 配对的工具结果或取消
```

**落地细节**

- 由控制器在起始权限解析、`SelectPermissionAsync` 和 Composer 属性变化三处同步更新同一个线程安全快照 `(mode, revision)`，仅真实变化递增。工具线程不直接读 UI 控件。现有 `PermissionChanged → SetItemPermission` 继续保存规范值。
- 每条请求生成独立 `RequestId`，绑定 `SessionId`、`TurnId`、原始调用 ID、不可变命令、工作目录、超时、后台标记。`AcpPermissionRequest.ToolCall` 使用 `Kind="execute"`。选项固定为 `allow_once`、`reject_once` 两种 kind，只认本次选项集中的精确 ID。Bash 不走自有 MCP 免审判断。
- 复用 `RunApprovalCardAsync` 的排队和待审批清理，沿用桌面默认 10 分钟审批超时。调用方取消、关标签、失去会话、无法取得审批结果或过期一律不启动。人工拒绝返回工具结果。用户停止或关闭会话按取消结束，不再次向模型请求。
- 保留公共入口返回 `Task<string?>`。新增内部决策结果至少含 `Decision`、`Source`、`RequestId`、`ModeRevision` 和时间。通过实际命中的分支记录 `User / Full / Plugin / Timeout / Cancelled`，不能根据当前按钮状态倒推。原卡片超时和取消都可能得到空值，需在取消注册处传出准确原因。
- **权限切换与执行竞态。** 已弹出的询问切为 Full 时不得自动替用户点同意，该卡继续等待明确选择。Full 降为询问时尚未启动的自动决定失效，重新发起一次人工审批。将模式版本校验和“登记为已启动”的操作串行化，避免检查后又切换的间隙。已启动的命令不因改档自动终止，用户可以停止。
- 启动前持久化决定，失败时不启动。成功启动后另写执行状态。审批成功不代表命令执行成功。重复答复、过期卡片以及日志回放不得导致第二次执行。

### 6.3 Bash 生命周期

保留 [FreeHandShell](../../ShoneCode/src/ShoneCode.Runtime/FreeHandShell.cs) 对超时范围 1–86400 秒的检查、默认 120 秒、不加载登录脚本、输出排空和取消进程树。将 `FindWindowsBash` 与系统分支下移到 Platform 家族，后台任务由 `BackgroundJobRegistry` 跟踪。工具进程不注入模型 API 密钥，清理可能继承的敏感环境变量和 `BASH_ENV`。

- 前台命令跟随当前回合取消。后台任务有单独的会话生命周期令牌和任务超时，记录所属 `TurnId`。正常回合结束后可继续运行。停止当前回合时终止该回合启动的后台任务，关闭、清空或切换会话时停止该会话剩余任务并等待日志关闭。
- [AwBackgroundShellTracker](../src/Octopus.App/AgentGui/Live/AwBackgroundShellTracker.cs) 用于展示，进程所有权留在注册表。活动托盘如使用 `AcpAsyncTaskEvent`，不得把任务类型标为 `turn`，也不得与 Shell 跟踪器重复创建两条活动。结束上报 completed、failed 或 stopped。单独的停止操作按 `JobId` 发送给当前会话注册表。
- 取消、审批和任务清理不得同步阻塞 UI。原版协调器的 10 分钟总时限与流层的 15 分钟不直接叠加。建议把网络超时、命令超时与人工等待分开，工具轮数和会话用量可配置，禁止用无声重发来恢复不确定的执行结果。

## 7. 会话与三类数据

### 7.1 标识与文件布局

`ProjectItem.Id` 是标签标识，`ProjectItem.AcpSessionId` 复用为稳定的 FreeHand 会话标识。新会话由宿主生成 `fh-` 加 32 位 GUID 文本。`TurnId` 每次提交生成，`CallId` 在回合内唯一。不要把工作目录、标签名或来自模型的字符串直接拼接成存储路径。

建议在 `IAppPaths.DataDirectory` 下创建以下目录。项目 ID 和会话 ID 都要验证并限定到根目录内。`meta.json` 还要核对工作区和规范化工作目录，避免同项目的两个 worktree 误用同一上下文。

```text
freehand/v1/<project-id>/<session-id>/
  meta.json                  版本、会话归属、后端引用、模型、标题、更新时间、回合状态
  session.lock               活动会话独占写入租约
  model/transcript.json      模型可直接编辑的 items
  model/last-good.json       宿主保留的上一次有效快照
  history/events.jsonl       只追加的界面事件
  approvals/decisions.jsonl  请求、决定、来源与执行状态
  jobs/<job-id>.log          有大小与保留期限的后台输出
```

| 数据 | 写入方 | 读取和恢复规则 |
|---|---|---|
| 模型上下文 | FreeHandLoop 和模型通过获准的 Bash 编辑 | 仅从有效 transcript 构造下一次请求。系统指引由宿主另行提供。模型删去的对话不能被自动补回 |
| 界面历史 | 宿主记录可见提问、助手输出、工具摘要、用量、失败与中断 | 只用于显示、检索和导出。禁止把完整历史、隐藏提示或历史审批按钮送入新回合 |
| 审批记录 | 宿主记录请求、权限版本、决策、来源、时间和命令执行状态 | 支持按调用关联展示。恢复时只读，不提供活跃许可。未决请求标为中断，不恢复为可点击审批 |

三种存储是**逻辑分离**。Full Access 下 Bash 仍具备当前用户的文件权限，普通目录不能保证历史或审批文件防篡改。系统提示仅透露可编辑 transcript 的路径。日志不记录密钥、完整环境、认证头或模型请求体。终端输出和命令可能含私人信息，展示与落盘前做脱敏、截断，审批时仍须让用户看清实际执行内容。

### 7.2 上下文算法

1. 启动时取得 `session.lock`，覆盖整个连接生命周期。移除原版 `RunLoopAsync` 内的重复加锁。同一会话第二个标签优先聚焦已有标签，否则显示占用，禁止第二个写者。
2. 新回合把本次 `WirePrompt` 与选择路径加入 transcript 一次。用户的 `VisibleText` 单独保存。不要从 UI 条数推算 `HistoryCount`。保留手动读取 `transcript.Messages()`，不复用会把已删除内容重新带回的模型 SDK 会话。
3. 每轮模型输出完整后，按调用顺序执行工具。工具可改写 transcript。每轮结束重新读取，检查 JSON 大小、角色、必填内容、仅 bash、ID 及调用和结果配对。有效则采用编辑，无效则保留本轮开始的有效内容并显示诊断。随后追加本轮实际已完成的工具对和助手内容，采用同目录临时文件、刷新和替换。
4. 工具批次部分完成时保留已经取得的结果。对尚未执行的调用不伪造成功结果。已开始但退出状态不明的调用标成中断，恢复时不自动补跑。`last-good.json` 只保存已校验版本，损坏的候选不得覆盖它。
5. 保留时间线中的历史内容。对 FreeHand 禁止自动从 `AwSessionTaskMemory`、`_memoryReminder`、多 Agent handoff 或外部 CLI transcript 重建模型上下文。用户明确选中的引用或路径可作为新输入。若缺少有效上下文，允许只读查看历史并明确选择从备份恢复或另开新会话。

### 7.3 状态机与恢复

```mermaid
stateDiagram-v2
  [*] --> Opening
  Opening --> Idle: 新建或恢复成功
  Opening --> Faulted: 无效绑定或文件损坏
  Idle --> Running: 接受提示
  Running --> Waiting: 需要询问
  Waiting --> Executing: 允许
  Waiting --> Running: 拒绝并回传结果
  Running --> Executing: Full 自动允许
  Executing --> Running: 命令结束或后台已启动
  Running --> Idle: 回合结束
  Waiting --> Cancelling: 用户停止
  Running --> Cancelling: 用户停止
  Executing --> Cancelling: 用户停止
  Cancelling --> Idle: 清理完成
  Running --> Faulted: 不可恢复错误
  Faulted --> Opening: 显式重连
  Idle --> Closed: 释放或空闲挂起
  Faulted --> Closed: 关闭
  Closed --> [*]
```

- **新建与恢复。** 复用 `OnSessionStarted → SetItemSessionId(..., isAcp: true)`。`StartAsync` 恢复时在订阅已建立、`Bridge.FinishHistoryReplay` 之前按顺序发回放事件。已有时间线由 `BeginHistoryReplay` 的接受策略去重。不要再从 `AwMultiAgentTimelineLoader` 预填相同历史。未实现恢复前不声明 `LoadSession`，防止 `CanReopenSession` 误判。
- **历史切换。** [ListHistoryPageAsync](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.History.cs) 可调用现有传输的 `ListSessionsAsync`。FreeHand 断开时直接读取本地索引。`LoadHistorySessionAsync` 当前会在失败后尝试外部 transcript，应增加专用分支，先验证目标，再切换，保留原会话或明确显示恢复失败。
- **取消和排队。** `CancelTurnCoreAsync` 可能同时取消令牌和调用 `CancelAsync`，两者共用同一清理任务。控制器连续发送时有 5 秒等待上限。即使上层超时，新会话循环仍要守住单回合互斥，上一回合未退出不得写入下一条。使用 `IsAwaitingIdle` 和 `WaitForIdleAsync` 配合队列。
- **空闲和关闭。** 无审批、无队列、无后台任务后才允许空闲挂起。空闲恢复保留现有 UI，关闭标签释放资源但保留文件。重置对话创建新 ID，不直接删除旧记录。启用“重启恢复”才自动复用项目项的会话 ID。关闭该选项时旧会话仍可从历史列表打开。
- **模型与提供商切换。** 当前回合内固定后端。模型切换只在空闲时提交。跨提供商切换建议明确提示是否把既有模型上下文发送给新服务，默认新建会话。切换失败保留原有绑定，不先修改持久化选择。
- **崩溃恢复。** 每条日志含 `schemaVersion`、`seq`、`eventId`、`turnId` 与时间。每个会话一个顺序写入器。提交边界写入开始与结束标记，末尾半行可忽略并提示，文件中段损坏停止自动恢复。上次未结束的回合和命令显示“中断/结果未知”。不自动重发、不复活审批、不沿用后台 PID。

## 8. 现有源码修改清单

下表按实施批次列出修改位置。新增文件见第 2 节。行号容易随工作分支漂移，优先按类名和方法名定位。

| 批次 | 文件 | 要修改或核对的内容 |
|---|---|---|
| P0 | [Octopus.slnx](../Octopus.slnx)、[Directory.Packages.props](../Directory.Packages.props)、[Octopus.App.csproj](../src/Octopus.App/Octopus.App.csproj) | 添加新库、测试、集中版本与桌面项目引用。默认不带 RID 构建 |
| P1 | [AwAppRegistration.cs](../src/Octopus.App/Composition/AwAppRegistration.cs) | 注册目录视图、后端解析、会话工厂、存储和桌面路由。`CreateWorkbenchRuntime` 使用桌面目录，保留测试替换工厂的能力 |
| P1 | [IAwAgentTransport.cs](../src/Octopus.App/AgentGui/Live/IAwAgentTransport.cs) | 增加可选绑定与双文本提交入口，复用自定义会话工厂、订阅和释放。外部传输 API 不变 |
| P1 | [OctopusAwShell.awaui](../src/Octopus.App/Shell/OctopusAwShell.awaui)、[AwLauncherMenuView.awaui](../src/Octopus.App/Launcher/AwLauncherMenuView.awaui) | `BuildLauncherAgents`、展开菜单、快捷启动和预设路径允许本机内置项。排除远端回退和终端按钮 |
| P1–P2 | [AwAgentLaunchPanel.awaui](../src/Octopus.App/Launcher/AwAgentLaunchPanel.awaui) | `RebuildBackends`、`RebuildPermissions`、模型选择和 `Launch` 走托管提供商、两档权限与仅 GUI。隐藏 CLI 预览、MCP 和无关选项 |
| P1–P2 | [AwWorkbenchRuntime.cs](../src/Octopus.App/Runtime/AwWorkbenchRuntime.cs) | `OpenAgentTab`、`OpenAgentTerminalTab`、`PopulateAgentCatalogEngines`、`SelectAvailableAcpEngines`、扫描后刷新、`PrepareAgentControllerBackendAsync` 与切换路径。逻辑移到新增 partial 文件 |
| P1–P4 | [AwAcpSessionController.cs](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.cs) | `StartCoreAsync` 传绑定，`SendPromptCoreAsync` 分流双文本，规范化和转发权限，限制不适用的上下文注入，保持预算/排队/停止/回放 |
| P1 | [AwDesktopConversationHost.cs](../src/Octopus.App/Remote/AwDesktopConversationHost.cs)、[AwDesktopSessionHost.cs](../src/Octopus.App/Runtime/AwDesktopSessionHost.cs)、[AwCollabBridge.cs](../src/Octopus.App/AgentGui/Live/AwCollabBridge.cs) | 拒绝外部附着、协作派发和后台创建。工作台跳过相关注册。检查插件入口与恢复旧项时不能绕过 |
| P2–P3 | [AwAgentGuiModels.cs](../src/Octopus.App/AgentGui/AwAgentGuiModels.cs)、[AwAgentComposerView.awaui](../src/Octopus.App/AgentGui/AwAgentComposerView.awaui)、[AwAgentGuiTabView.awaui](../src/Octopus.App/AgentGui/AwAgentGuiTabView.awaui) | 暴露内置能力标志，限制附件、模型和操作入口，显示权限风险与后台任务。优先复用现有权限组件和时间线 |
| P3 | [AwAgentTurnBridge.cs](../src/Octopus.App/AgentGui/Live/AwAgentTurnBridge.cs) | `HandlePermissionRequestAsync` 抽出共用决策，`RunApprovalCardAsync` 保留取消/超时原因。无需改其他 Agent 的策略 |
| P3 | [Platform 抽象](../src/Octopus.Platform/Abstractions.cs)、[Windows](../src/Octopus.Platform.Windows/WindowsPlatformServiceCollectionExtensions.cs)、[Linux](../src/Octopus.Platform.Linux/LinuxPlatformServiceCollectionExtensions.cs)、[macOS](../src/Octopus.Platform.MacOS/MacOSPlatformServiceCollectionExtensions.cs) | 复用 `IExecutableLocator` 与登录环境。新增 Bash 定位服务，Windows 查找 Git Bash，其余平台定位 bash。新库接收已解析路径 |
| P4 | [AwAcpSessionController.History.cs](../src/Octopus.App/AgentGui/Live/AwAcpSessionController.History.cs)、[AwWorkbenchRuntime.SessionHistory.cs](../src/Octopus.App/Runtime/AwWorkbenchRuntime.SessionHistory.cs) | 接入列表、重开和错误提示。跳过外部来源、重复预加载和默认回退。核对清空、恢复及导出行为 |
| P5 | [AwBackgroundShellTracker.cs](../src/Octopus.App/AgentGui/Live/AwBackgroundShellTracker.cs)、[AwAcpIdleReaper.cs](../src/Octopus.App/AgentGui/Live/AwAcpIdleReaper.cs) | 验证任务在回合结束后持续显示、停止与最终退出。只在现有状态无法表达时补映射，禁止回收有活动任务的会话 |
| 全程 | [AgentIcon.cs](../src/Octopus.App/Common/Icons/AgentIcon.cs)、[AppLangResourceKind.cs](../src/Octopus.App/Localization/AppLangResourceKind.cs)、[en-US.xlf](../src/Octopus.App/Localization/en-US.xlf)、[zh-CN.xlf](../src/Octopus.App/Localization/zh-CN.xlf) | 补图标回退、内置徽标、无模型、缺 Bash、危险权限、占用、恢复失败、任务中断等双语文案 |

**保持不变的边界**　不在共享 `Agents/Catalog` 中增加会被所有宿主读取的 CLI 定义，不给 `AgentScanner` 伪造安装项，不改 `AcpProcessSessionFactory`、远程协议、CLI、Host 或移动端。自定义桌面目录存在的目的就是让这些入口不依赖 FreeHand。若未来要加入无界面宿主，再单独评估上移适配层。

## 9. 分阶段实施与验收

各阶段均保留可运行状态。初期用桌面内部功能开关控制目录和路由同时启用。开关关闭时，保留历史文件，旧 FreeHand 项仅提示功能关闭，不能降级成 CLI。

| 阶段 | 工作及建议人日 | 完成标准 |
|---|---|---|
| P0 工程与模型实验 | 1–2 天。建立项目、引用和测试夹具。移植流校验与最小模型调用 | JIT 构建成功。模拟 SSE 能返回中文增量、用量、完整工具请求。错误流和截断流均不触发执行 |
| P1 先打通桌面 | 2–3 天。目录、仅 GUI 启动、工厂、假会话、双文本提交和执行位置限制 | 无外部 Agent 安装时可选 FreeHand。假会话显示两段文字、一个工具和结束状态。无外部进程启动。原有 Agent 正常启动 |
| P2 真实模型回合 | 2–4 天。提供商选择、密钥获取、模型循环、路径输入、最小上下文存盘 | 连续两次对话可用，模型收到正确路径和上下文。取消后可再次发送。先用模拟工具，未接好审批前不运行真实命令 |
| P3 权限与前台 Bash | 3–5 天。平台定位、逐条审批、Full、结构化输出、审批持久化、取消进程树 | 同轮两条命令逐条问，拒绝零执行。Full 普通命令无卡且有记录。切换权限、过期答复、插件拒绝和超时均通过测试 |
| P4 上下文与恢复 | 3–5 天。可编辑 transcript、历史、故障恢复、列表、独占锁及多标签 | 模型删去的旧内容重启后仍不送回。界面保留旧历史和决策。恢复不执行历史命令，两个标签不串线 |
| P5 后台与收尾 | 2–4 天。任务管理、日志、空闲回收、Responses 验证、回归与实际桌面走查 | 后台命令能跨回合运行、可停止，关闭无遗留。两种模型协议分别验证。现有 ACP 审批和终端回归通过 |

合计约 **13–23 个有效人日**，按一人熟悉仓库、当前 Windows 桌面为主要验收环境估计。未计入其他操作系统实机验证、更多模型协议和原有项目的独立故障。P3 后可试用前台命令，P4 后具备完整的连续会话体验。若优先验证可用性，先完成 P0–P4，再开放后台开关。

### 9.1 必须覆盖的测试

| 测试组 | 关键断言 |
|---|---|
| `FreeHandLoopTests` | 复用 [LocalSseFixture](../../ShoneCode/tests/ShoneCode.Tests/LocalSseFixture.cs) 的本地流思路。普通文本、多调用、重复 ID、截断、未知工具、错误参数、空回复、断网与用量不重复 |
| `FreeHandApprovalTests` | 将 [OneGrantCoversLaterCommandsAndFollowUpsUntilRevoked](../../ShoneCode/tests/ShoneCode.Tests/FreeHandAgentTests.cs) 改为两档行为测试。覆盖连续两次批准、先拒绝后允许、Full 自动决定、Full 切回询问、插件强制询问、双击及旧请求失效 |
| `FreeHandTranscriptTests` | 有效精简、非法角色、孤立工具结果、半批次取消、损坏备份恢复。断言第二次请求体不含已删除片段，展示日志仍含原文，伪造历史不能产生授权 |
| `FreeHandShellTests` | 移植 [现有 Shell 测试](../../ShoneCode/tests/ShoneCode.Tests/FreeHandShellTests.cs)。目录含空格和中文、Git Bash 缺失、输出截断、超时、取消子进程、后台日志关闭及环境变量隔离 |
| `FreeHandSessionTests` | 稳定会话 ID、独占锁、并发不同会话、提交回调恰好一次、事件回放顺序、超时后无重入、重复关闭、最后释放锁 |
| `FreeHandDesktopTests` | 从启动器到实际控制器，验证两档 UI、模型与切换、隐藏无关功能、重启恢复、失效后端、远端/沙箱拒绝及关闭开关。用假模型、假执行器和临时数据目录 |
| 回归 | 参考 [LiveAcpSessionTests](../tests/Octopus.App.Tests/LiveAcpSessionTests.cs) 和 [LauncherParityTests](../tests/Octopus.App.Tests/LauncherParityTests.cs)，验证外部 Agent 的启动、授权、取消、历史与终端入口不变 |

ShoneCode 的测试迁入本仓库时采用 xUnit v3，异步测试传递 `TestContext.Current.CancellationToken`。桌面测试使用 [AwTestApp.Fresh()](../tests/Octopus.App.Tests/AwTestApp.cs) 及独立临时目录，不访问真实用户数据。保持无界面调度线程一致。

### 9.2 实施后的验证命令

以下命令在仓库根目录执行，新增项目和测试类完成后才可全部运行。测试所用模型服务应为本地模拟服务，真实提供商仅用于手动走查。

```powershell
dotnet build Octopus.slnx -c Release
dotnet test tests/Octopus.FreeHand.Tests -c Release --no-build
dotnet test tests/Octopus.Platform.Tests -c Release --no-build
dotnet test tests/Octopus.Acp.Tests -c Release --no-build
dotnet test tests/Octopus.Terminal.Tests -c Release --no-build
dotnet test tests/Octopus.Terminal.AwAUI.Tests -c Release --no-build
dotnet test tests/Octopus.Agents.Tests -c Release --no-build
& 'tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests.exe' -class Octopus.App.Tests.FreeHandDesktopTests
& 'tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests.exe' -class Octopus.App.Tests.FreeHandExecutionTests
& 'tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests.exe' -class Octopus.App.Tests.BackgroundShellConvergenceTests
dotnet run --project src/Octopus.App -c Release --no-build
```

完整桌面测试在 Bash 中运行 `tools/run-app-tests.sh -c Release`。桌面修改按仓库 AwAUI 调试流程核对启动器、权限卡、工具输出和重启回放的实际截图。用隔离的临时 Git 项目验证下列场景，记录每次模型请求体、实际执行次数和界面历史的差异时应先脱敏。

1. 在每次询问模式请求两条无副作用的测试命令。首条拒绝，第二条允许。确认只有第二条被执行，历史有两条不同决定。
2. 切换 Full Access，连续两轮各发一条命令。确认无需弹卡且各有自动批准记录。切回每次询问，下一条恢复人工确认。
3. 让模型从上下文删除一段带唯一标记的旧对话。关标签再打开，验证请求体不含该标记，时间线仍可读，审批不会重现为待办。
4. 在另一个 worktree 同时启动第二个 FreeHand 标签，停止第一个标签的长任务。验证第二个标签、现有外部 ACP 标签和终端均不受影响。

**实施起点**　先用 P1 的假会话证明现有时间线、审批和停止链路可以复用，再把 ShoneCode 模型循环接上。最终验收时分别核对三件事。每条实际执行的命令都有对应许可，恢复后的模型输入保留用户认可的上下文编辑，用户仍能查到完整对话和审批结果。
