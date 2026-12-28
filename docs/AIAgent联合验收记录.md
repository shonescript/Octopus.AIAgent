# AIAgent 联合验收记录

2026-12-28 · Windows x64 · .NET SDK 11.0.101 · Release · [已批准的接入方案](AIAgent移植实施方案.md)

**Release 构建和 98 项桌面专项回归通过。** 10 个测试项目合计 3,466 项通过、67 项跳过、8 项失败。8 项失败都在原始基线复现，详见下文。

本次交付包含桌面本机项目和本机 Git worktree。AIAgent 使用 Microsoft Agent Framework 的 `ChatClientAgent`，在 Octopus 进程内管理回合和工具。模型请求仍会发送给所选供应商。启用 MCP 后，发送时发现工具可能启动本地进程或连接服务。

## 在工作台复核

1. 在供应商设置中配置可直连的 Chat Completions 或 Responses 模型。在 MCP 设置中给 AIAgent 分配所需服务。使用测试工作区，默认保留「每次询问」。
2. 在本机项目或 worktree 中新建 AIAgent 会话。核对模型、记忆来源、角色和服务。用 `/` 或 `@` 选技能。选择自定义角色后，后续回合会重新读取其文件。切换回「默认智能体」可清除角色。
3. 附加文件并要求模型查询服务、检查文件和运行后台命令。附加文件只提交路径。审批卡应分别显示目的地和参数、命令和执行目录。模型自行读取技能资源也须经过审批。命令按当前用户的系统权限执行，工作目录不提供沙箱隔离。
4. 在会话的「MCP 服务」里关闭某项服务，检查已有后台任务仍在。换同一供应商的模型，重开历史，检查原会话的服务开关、角色和历史。单纯回放不会调用模型、运行命令或连接 MCP。
5. 可用环境变量 `OCTOPUS_AIAGENT=0` 单独关闭本入口。FreeHand 仍受 `OCTOPUS_FREEHAND` 控制。两个保留 ID 均不可被同名外部定义接管。

## 验证证据

### 双协议回合

[桌面联合测试](../tests/Octopus.App.Tests/AiAgentIntegrationTests.cs) 使用真实控制器、回环模拟模型、真实 stdio MCP 子进程和 Git Bash。以下结果在 Chat Completions 和 Responses 各执行一次。测试使用含中文和空格的临时 worktree。

| 观察点 | 每种协议的结果 |
|---|---|
| 首次请求 | 含 `attached.md` 路径、选定技能、角色和当前 worktree 的规则与记忆。未含附件正文、未附加文件正文、未选择的规则、技能附属资源或模拟服务凭据 |
| 首轮 | 5 次模型请求，4 次人工批准，按 `skill → docs → write → job` 逐个结算。每次续答中角色指令只出现一次 |
| 服务调用 | stdio 建连 1 次，`tools/call` 1 次，原工具名 `lookup`，结果标记 `MCP_ANSWER` 出现在下一请求中 |
| 文件及任务 | 前台 Bash 获准后读取未附加的 `unselected.txt`，将 `attached.md` 从 `UNSENT_FILE_BODY` 改为 `UPDATED`。后台 Bash 在回复和后续发送后仍运行，用户可单独终止 |
| 继续与重开 | 同供应商换模型后关闭服务，更新项目记忆，继续发送 1 次，重开后再发 1 次。累计共 7 次模型请求。重开本身无新增调用，连接和调用总数均保持 1 次 |
| 失败路径 | 审批时换技能资源、拒绝、插件强制询问和撤销均有测试。角色文件缺失时保留草稿、技能及选择，恢复文件后可重发。切换和取消角色不会带入旧角色指令 |

从断言中摘出的 MCP 请求业务字段如下，省略传输编号和协议协商数据。

```json
{
  "method": "tools/call",
  "params": {
    "name": "lookup",
    "arguments": { "query": "release-summary" }
  }
}
```

### 桌面实窗

使用独立数据目录运行 AwAUI 桌面调试，借助 `awaui debug snapshot` 和 `verify --since … --screenshot` 检查界面。测试用本机模拟 SSE 模型与 Streamable HTTP MCP，实际运行 Git Bash。以下是不同检查点的实窗局部截图，已裁去本机账号和无关区域。

| 复核项目 | 截图 |
|---|---|
| 输入框区分技能来源，显示记忆和项目规则 | [技能和上下文](aiagent/skills.png) |
| 选择自定义角色，保留已选技能和模型 | [角色菜单](aiagent/role.png) |
| MCP 卡显示服务、工具、回环目标和本次参数 | [审批卡](aiagent/approval.png) |
| 模型完成回复后仍显示正在运行的后台任务 | [后台终端](aiagent/background.png) |
| 重启后恢复历史与记忆来源，本会话的文档服务仍关闭 | [历史重开](aiagent/reopen.png) |

### 代码与扩展

- [无 UI 的共用库](../src/Octopus.InProcessAgents/) 提供双协议流式处理、工具配对、上下文与备份、会话锁、前后台 Bash。共用类型沿用原 FreeHand 命名空间，既有 `freehand/v1` 会话无需迁移。AIAgent 使用独立 `aiagent/v1` 目录及 `ai-` 会话 ID。
- [定义与接口](../src/Octopus.AiAgent/AiAgentDefinition.cs) 和 [桌面注入样例](../tests/Octopus.App.Tests/AiAgentExtensionTests.cs) 展示如何注册一个只允许 `review` 的定义、上下文提供者和工具来源。注入的定义作用于 AIAgent 入口。改变定义 ID 后，旧定义的上下文不能继续使用。用户角色文件只提供指令。
- [工具分派](../src/Octopus.AiAgent/AiAgentLoop.cs) 将声明交给模型，执行入口留给宿主。扩展需提供工具版本和撤销令牌，权限或实现变化时取消令牌。参数通过 `JsonSchema.Net` 校验，远程 schema 引用被拒绝。扩展与内置工具使用相同的[审批及审计流程](../src/Octopus.App/AgentGui/InProcess/InProcessApprovalBridge.cs)。
- [技能目录](../src/Octopus.Plugins/Skills/AgentSkillCatalog.cs) 和 [记忆预览](../src/Octopus.Agents/Memory/AgentMemory.cs) 绑定实际工作区。模型申请读取技能时，审批前检查文件标识与变更时间，批准后核对实际读取句柄与路径。文件系统不能提供可靠版本信息时，拒绝模型发起的延迟读取，用户仍可显式选择技能。
- [MCP 会话](../src/Octopus.Runtime/AiAgent/) 按绑定的项目处理团队信任、禁用名单、插件授权和服务选择。`null` 继承分配，`[]` 关闭，列表指定服务。[传输测试](../tests/Octopus.Agents.Tests/McpToolSessionTests.cs) 覆盖 stdio、Streamable HTTP 和传统 SSE。[作用域测试](../tests/Octopus.Cli.Tests/AiAgentMcpSessionTests.cs) 覆盖插件、凭据隔离、超时和撤销。
- [团队策略测试](../tests/Octopus.App.Tests/AiAgentTeamPolicyTests.cs) 覆盖强制模型、模型名单和完全访问的限制。强制仅规划或必须使用团队代理时，AIAgent 无法满足约束，会拒绝启动。

## 工程检查

- `dotnet build Octopus.slnx -c Release` 通过，0 个警告、0 个错误。
- 已对本次变更的 C# 文件运行 `dotnet format Octopus.slnx`。全解决方案的 `dotnet format whitespace Octopus.slnx --verify-no-changes` 与 `git diff --check` 通过。格式化工具提示工作区加载警告。全方案代码风格预检另报 16 个无关文件的既有导入顺序问题，未改动这些文件。
- 桌面专项回归使用已构建的测试宿主，98 项全部通过，覆盖 AIAgent、FreeHand、输入框、MCP 设置、定义扩展、团队策略和历史。
- 完整桌面测试初次按默认分组运行时出现内存不足。改用仓库脚本 `tools/run-app-tests.sh -c Release --no-build -n 24` 分组运行。下表的桌面合计已包含专项回归。

| Release 测试项目 | 通过 | 跳过 | 失败 |
|---|---:|---:|---:|
| AiAgent | 24 | 0 | 0 |
| FreeHand | 112 | 0 | 0 |
| Cli | 98 | 0 | 0 |
| Storage | 137 | 0 | 0 |
| Plugins | 367 | 4 | 0 |
| FileSystem | 141 | 0 | 0 |
| Platform | 258 | 0 | 0 |
| Acp | 260 | 1 | 0 |
| Agents | 760 | 58 | 3 |
| App | 1,309 | 4 | 5 |
| **合计** | **3,466** | **67** | **8** |

Platform 首次运行时继承了实窗调试专用的 `OCTOPUS_DATA_DIR`，导致默认目录测试失败。移除该测试环境变量后全项目 258 项通过，表中采用复测结果。

### 已知基线问题

在独立目录从 `8fcde466` 提取未改动基线，使用同一台 Windows 机器编译 Release 并逐类复测。

- Agents 的 `ProviderGatewayTests.Parallel_model_overlays_do_not_overwrite_the_default_or_native_config` 在 `codex`、`deepseek-harness` 和 `kimi` 三组参数下均可在基线复现，异常为 `AtomicFile.cs` 第 109 行替换文件时访问被拒绝。
- 桌面基线可复现 `CloudDesktopPaneTests.cs:246` 的云桌面弹窗、`FleetWorkbenchTests.cs:970` 的设备菜单、`PastedImageTests.cs:319` 的图片粘贴和 `ShellWorkspaceTests.cs:761` 的窗口命中检测失败。
- 桌面 `RemoteBotConversationParityTests.Sending_uploads_attachments_and_passes_mentions_on` 在 UI 调度器检查中偶发线程归属异常。基线单类复测第 2 轮复现，当前版本单类连续 3 轮各 34 项全部通过。表中保留全量运行的结果。

本次验证限于 Windows 本机，使用临时项目和模拟服务。没有向真实模型供应商发送数据，也未在 Linux、macOS 或 NativeAOT 发布件上验证。没有发布版本或改变远端通信协议。
