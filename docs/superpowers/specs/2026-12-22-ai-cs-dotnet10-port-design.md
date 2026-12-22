# AI-CS Go 后端移植到 .NET 10：设计规格

## 目标

在 AI-CS 中并行构建一个 .NET 10 后端，对锁定版本的 Go 后端保持可观察行为等价。Next.js 前端和现有 HTTP/WebSocket 契约保持不变；Go 后端保留为可运行参照，直到所有功能通过差分验收后再切换部署。

## 已确认范围

- 移植 AI-CS 的完整 Go 后端：认证/权限、客服和访客会话、消息、配置、FAQ/知识库/文档导入与分段、RAG、文件上传、离线邮件、日志、分析、地理位置、WebSocket 与可选 Redis 跨实例广播。
- 在 AI-CS 仓库新增 `backend-dotnet/`，目标框架 `net10.0`；保留现有 Go `backend/` 和 Next.js `frontend/`。
- 保留根路径和 `/api` 两套 HTTP 路由、请求/响应/错误形状、鉴权、静态文件 URL 与 WebSocket 消息契约。
- 新目标环境使用 Supabase Postgres、Compendium 事件存储、Pgvector 和 Supabase Storage；不迁移现有 MySQL 或 Milvus 数据。新安装的默认管理员创建和配置仍按对应行为实现。
- 固定快照，不承诺自动跟进后续 Go 主线；无交付期限，按完整范围分阶段实施，不主动删减功能。

## 参照版本与依赖锁

| 项目 | 固定基线 |
|---|---|
| Go 行为参照 | `geffzhang/AI-CS`，`19b298db1d7e47f5532ddcea6051c2e9e3f2988d` |
| Compendium 设计/API 参照 | `E:\GitHub\Compendium`，`c638eb2f2872335f4effcad4d7baabe2d81a1996` |
| SDK | .NET 10；Compendium 仓库 `global.json` 固定 SDK `10.0.100` |
| `Compendium.Adapters.Supabase` | `1.1.0-preview.4` |
| `Compendium.Adapters.Pgvector` | `1.0.0-preview.0` |
| `Compendium.Adapters.PostgreSQL` | `1.0.2`，Compendium 仓库包版本表当前固定值 |
| `Microsoft.Extensions.AI` | `11.1.0` |

Supabase 与 Pgvector 包可在 NuGet.org 查到。当前开发环境只配置 Huawei NuGet 镜像；实现时必须确认目标后端能从可用源还原这些版本，不得加入任何私有 feed 凭据。

Supabase adapter 实现 Supabase Storage 的 `IObjectStore`，不是关系数据库 CRUD adapter。Pgvector 实现向量存储 `IVectorStore`。Supabase Postgres 上的业务事件存储由 Compendium PostgreSQL adapter 提供；应用还需维护查询投影。

AI 对话与 Embedding 使用 `Microsoft.Extensions.AI` 11.1.0：业务服务依赖 `IChatClient` 和 `IEmbeddingGenerator<string, Embedding<float>>`，图像生成在供应商支持时通过该版本的实验性 `IImageGenerator` 接入。不引用 `Compendium.Abstractions.AI` 作为 AI/Embedding 主抽象。为保留 AI-CS 可配置的 OpenAI-compatible API URL、模型、key 和 adapter config，供应商传输实现必须适配 MEAI 接口，并覆盖图像内容、工具调用、流式和已有错误语义。

每次开始实现前检查 Go/Compendium 参照锁；如锁定 commit 漂移，先作显式决策，不能混用修订版。

## 方案选择

采用并行、行为等价迁移：

1. 新增 .NET 后端，Go 后端保持可运行。
2. 逐域实现与验证，不按 Go 文件机械翻译。
3. 对同一组稳定输入运行 Go 与 .NET 实现，比较可观察结果。
4. 所有必须等价项通过后，再单独制定部署切换步骤。

立即替换 Go 会丢失运行时差分参照；仅实现垂直切片则不满足完整后端范围。

## 架构与数据流

### 分层

- **ASP.NET Core Host**：HTTP、WebSocket、静态兼容路由、认证中间件、配置和依赖注入。
- **Compendium Core/Application**：领域模型、命令/查询处理、事件和 `Result<T>/Error`。
- **事件存储**：Compendium PostgreSQL adapter 将 Supabase Postgres 作为唯一业务写入真相。
- **查询投影**：应用维护可重建的 Postgres 查询模型；列表、筛选、分页、分析和工作台 API 从投影读取，不扫描全事件流。
- **基础设施**：Supabase Storage 文件对象、Pgvector 嵌入/检索、MEAI `IChatClient`/`IEmbeddingGenerator`/（支持时）`IImageGenerator`、Serper/SMTP/GeoIP 客户端、WebSocket Hub 和可选 Redis 广播。

事件溯源涵盖所有持久业务状态：用户/权限、会话/消息、AI/Embedding/Prompt/邮件配置、FAQ、知识库、文档、分段和可变平台配置。日志、分析汇总、在线连接状态、embedding 与投影属于运行态或可重建派生数据，不作为第二份业务真相。该产品保持单站点语义，不新增多租户行为。

### 命令、查询与副作用

1. 命令经领域校验后追加事件；预期业务失败作为 `Result<T>` 返回。
2. 投影从事件更新查询模型，API 返回既有 DTO 形状。
3. 事件消费者通过持久游标和事件 ID 幂等键驱动投影及外部副作用。AI 回复仍异步生成；SMTP、WebSocket 和 Redis 副作用可在进程重启后恢复处理。
4. 消息事件提交后广播既有 WebSocket 事件；AI 回复单独追加为新消息事件。保留人工会话全员广播、访客状态、已读、草稿输入等现有规则。
5. Compendium PostgreSQL adapter 不提供本应用所需的副作用 outbox；可靠消费者/投影游标由应用在同一 PostgreSQL 中实现，并通过故障注入和重启测试验证幂等及恢复。

### 存储

- 事件存储、投影与必要的幂等/游标元数据使用 Supabase Postgres；结构变更使用版本化 SQL migrations。
- Supabase Storage 保存头像和消息文件。投影存储对象键；对外保持 `/uploads/...` 形状，由兼容路由通过 Supabase Storage 读取对象，避免要求前端了解供应商 URL。
- Pgvector 保存知识库/FAQ embedding。新环境仅为新导入/更新内容生成向量；向量能力可按现有开关禁用或降级，事件数据库仍为必需依赖。
- 不实现 MySQL/Milvus 历史数据导入。文档运行时导入（文件、PDF、DOCX、URL）仍是产品功能，属于新库中的正常业务写入。

## HTTP、WebSocket 与认证契约

- 按 Go `router.go` 注册两套路径：根路径与 `/api` 前缀。
- 访客会话、会话访问令牌、客服 HTTP Bearer token、`X-Agent-Token`、`X-Conversation-Token` 和 WebSocket 查询参数保持现有语义。
- WebSocket 帧 JSON 字段、事件类型、范围、完成顺序及心跳/超时行为建立线路形状测试；重点包括 `new_message`、`messages_read`、`typing_draft`、`typing_stop` 和 `visitor_status_update`。
- 文件上传、读取、删除维持现有消息/头像 URL 与元数据形状。
- JSON 数字、缺失字段/null/default、时间表示和状态码均以锁定 Go 行为为准。

## 错误处理与安全

- 预期业务错误由 `Result<T>/Error` 表示，并在 HTTP 边界映射为 Go 现有状态码和 JSON（例如 `{"error":"..."}`）。
- 未预期错误在最外层记录 trace 与诊断信息并返回 500；不静默吞错、不提供成功形状回退。取消、超时、数据库故障、可选向量故障保持可区分。
- 密码保持 bcrypt 验证/散列语义。客服 WebSocket token 保持 24 小时 HMAC-SHA256 格式；HMAC 使用配置值的原始 UTF-8 字节，以支持并行验证时 Go token 兼容。访客 token 保持 256-bit 随机值，仅在创建/恢复 API 中按现有规则返回。
- 事件载荷不保存明文密码、API key、SMTP 密码或访客访问 token。配置密钥用 AES-256-GCM；每个敏感聚合随机生成 DEK，DEK 由 `ENCRYPTION_KEY` 包装。
- 密钥必须显式配置：AES 接受 64 位 hex（解码为 32 字节）或 32 字节原文；不复用 Go 的硬编码 fallback。硬删除时销毁该聚合的包装 DEK，清理投影、向量和对象；不可识别的事件封套元数据保留，重放跳过已擦除载荷。
- 数据库连接是启动必需项；向量库可选时的健康状态与聊天降级语义需独立于数据库健康状态。

## 行为基线与验证

当前 Go 后端仅有两个 GeoIP 格式单元测试，没有 HTTP/WebSocket 契约套件；README 链接的 API 文档不在锁定工作树中。因此实现行为以锁定 Go 代码和现有 Next.js 实际调用为准，不能把文档缺失当成跳过契约测试的理由。

验收证据包括：

1. 运行锁定 Go commit 的测试，并用黑盒驱动记录业务行为；C# 领域测试覆盖权限、默认值、状态转换、并发和错误结果。
2. HTTP 差分 corpus：路径、方法、状态码、JSON 字段、错误负载、请求默认值。
3. WebSocket 线路测试：鉴权拒绝、帧结构、事件顺序、心跳及重连。
4. 通过 MEAI 接口注入假 Chat/Embedding/Image 客户端，并用假 Serper/SMTP 传输验证请求字段、默认值、工具/多模态数据、出站线路和失败行为。
5. Testcontainers Postgres + pgvector：事件并发、重放、投影重建、删除/密码学擦除、向量检索。
6. Supabase Storage 使用可控 HTTP fake 验证上传/读取/删除；测试不依赖真实 Supabase 账户或服务密钥。
7. 将现有 Next.js 前端连到 .NET Host 做端到端 smoke；Go 参照继续运行。

完成门槛：Release build 为 0 警告/错误；.NET 测试非零且全通过；Go 参照测试通过；容器启动及前端 smoke 通过；HTTP/WS 差分为 0（下列已批准差异除外）；所有现有路由和功能清单逐项验收。最终验收账列出构建结果、测试总数/通过数/跳过数和未闭合风险。

## 已批准差异登记草案

| ID | 差异 | 决策与证据 |
|---|---|---|
| C01 | Go 实际 AES key 处理只接受 32 字节原文，否则静默回退硬编码值；README 则要求 64 位 hex。 | .NET 显式要求密钥，支持文档格式与 32 字节原文；WS HMAC 保持 Go 原始字节兼容。无历史数据迁移。添加 32-byte、64-hex、缺失/错误密钥和 Go/.NET HMAC 兼容测试。 |
| C02 | Go 对记录执行硬删除；事件源不可变，历史事件不能直接移除。 | 对敏感事件载荷做每聚合 DEK 包装；删除销毁 DEK 并清除投影/向量/对象，保留不可识别封套。测试确保擦除后重放不能恢复敏感值。 |
| C03 | Go 的 DB 提交后直接 goroutine/广播，进程重启可能丢失外部副作用；.NET 采用持久、幂等事件消费者。 | 保持用户可见消息与事件契约，接受更强的副作用恢复保证。故障/重启测试覆盖重复消费与恢复。 |
| C04 | 新环境不导入旧 MySQL/Milvus 状态。 | 用户明确选择 fresh storage；以全新实例验收，并确认不承诺历史 ID/数据连续性。 |

差异最终必须落入机器可读差异台账；每项包括现象、原因、决策和对应测试。

## 分阶段实施方向

1. 固定参照锁、收集 Go 行为基线与路由/前端调用清单。
2. 创建 .NET 10 Host、Compendium 依赖、Postgres migrations、测试容器和事件/投影骨架。
3. 移植认证、用户/权限和会话/消息领域，验证 HTTP/WS 契约。
4. 移植 AI/Embedding、文件/对象存储、FAQ/知识库、导入/分段和 RAG。
5. 移植分析、系统日志、离线邮件、GeoIP、Redis 广播及配置管理。
6. 执行完整差分、容器与前端验收；另行审批最终部署切换。

以上顺序是范围/依赖说明；实施前仍需生成逐文件任务、精确测试命令和检查点。

## 不在范围内

- Next.js 前端改写。
- 把 AI/Embedding 转回 `Compendium.Abstractions.AI`；该后端使用 MEAI 作为标准 AI 交换接口。
- 从 MySQL/Milvus 导入历史数据。
- 部署到真实 Supabase 项目或提交任何密钥。
- 自动追踪锁定 commit 之后的 Go 上游变化。
- 在未完成差分验收前删除 Go 参照实现。
