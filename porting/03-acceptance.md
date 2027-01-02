# 身份、人工聊天 HTTP 与实时通信验收

固定 Go `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`，Compendium `c638eb2f2872335f4effcad4d7baabe2d81a1996`。本账记录 Go 参照/差分器，以及 .NET 身份、人工聊天 HTTP 和独立 WebSocket 实时切片的量化验收；不代表其他后端域或生产检索健康能力完成。

## 重现

在仓库根执行。自动 Go 夹具要求 Windows 本地时区 `+08:00`，PowerShell 7.5+、Python 3、Go、Git、Windows `netstat`、本地 Docker Desktop `default` named-pipe context、可访问两个锁定对象的本地仓库。Compendium checkout 路径非同级时使用 `-CompendiumPath`。

```powershell
git cat-file -e '19b298db1d7e47f5532ddcea6051c2e9e3f2988d^{commit}'
git -C E:\GitHub\Compendium cat-file -e 'c638eb2f2872335f4effcad4d7baabe2d81a1996^{commit}'
git diff --quiet 19b298db1d7e47f5532ddcea6051c2e9e3f2988d -- backend
Push-Location backend
go test -count=1 -json ./...
go test -count=1 -v ..\porting\identity_health_test.go
Pop-Location
```

`identity_fixture.py` 由 PowerShell 通过私有进程管道启动。监督器从固定 commit 导出 `backend`，在仓库内唯一临时目录构建并运行 Go；不会加载项目 `.env`，不开 Milvus 或外部服务，且丢弃服务日志。每次新建独立 MySQL 容器和随机凭据，要求本地已有 `mysql:8.4.7` 锁定镜像（运行不拉取镜像），仅发布 loopback 端口，校验空库 `utf8mb4_unicode_ci` / `+08:00`。Embedding 假服务仅监听 loopback 并验证调用，依次返回 200、503、200、503。录制写文件前监督器再核对实际监听 PID、MySQL 容器身份、清理后的用户数量及假服务调用次数。正常完成或失败均关闭受控进程、容器/卷和临时目录。

```powershell
.\porting\Invoke-IdentityDiff.ps1 -Mode Record
.\porting\Invoke-IdentityDiff.ps1 -Mode Verify
python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests
$env:AICS_IDENTITY_INTEGRATION = '1'
python -B -m unittest -v porting.test_identity_diff.GoFixtureTests
Remove-Item Env:\AICS_IDENTITY_INTEGRATION
```

只有 `Record` 写期望文件，拒绝 `-BaseUri` 和 `-CorpusPath`；`Verify` 可借 `-CorpusPath` 读取副本但不会写入。两种模式向服务发请求前都验证各套 `scenarios.jsonl` 的用例集合严格匹配 `reference-lock.json`；Verify 还验证期望的根路径及 `/api` 用例集合。解析线路或语料时先递归拒绝重复 JSON 键（包括转义后的同名键），检查解码后的字段名和字符串值中的运行时凭据，再转为 map 和归一化。只允许登录响应根级合法签名字段携带其 token；不会把原值写入结果或诊断。

`Verify` 按用例、方法、实际请求路径（验证并绑定动态 ID）、状态、内容类型和 JSON 递归比较。对象不要求键顺序，数组要求顺序；缺失、空字符串、`null`、数字和字符串不同。ID、时间与令牌只在验证线路值后使用稳定占位符。

后续 .NET 验证可使用 `Verify -BaseUri http://127.0.0.1:18080`，只用于新建的空 PostgreSQL 实例和同样的测试时区/假服务，不允许外部录制。调用方负责生成并通过进程环境传入 `ADMIN_PASSWORD`、`IDENTITY_DIFF_AGENT_PASSWORD`、`IDENTITY_DIFF_RESET1_PASSWORD`、`IDENTITY_DIFF_RESET2_PASSWORD`、`IDENTITY_DIFF_NEW_PASSWORD`、`IDENTITY_DIFF_WRONG_PASSWORD` 六个互异临时口令及 `ENCRYPTION_KEY`，并显式设置 `IDENTITY_DIFF_DISPOSABLE=1`；管理员用户名 `identity-fixture-admin`。

## 结果

| 门槛 | 结果 |
|---|---|
| 固定对象、Go 树指纹与干净 Go 工作树 | 通过 |
| Go 编译与 `go test -count=1 -json ./...` | 编译通过；2 通过、0 失败、0 跳过 |
| Go `Record` / 新实例 `Verify` | 118 个用例、26 个方法/路径组合，差异 0 |
| 四个独立副本的 `Verify -CorpusPath <副本>` | 改状态码、删除字段、数字变字符串、删除期望用例：均退出 1，原始期望文件不变 |
| 审查回归 | 外部 Record、同步删除输入及双前缀期望、重复 JSON 键、转义后的运行时密钥均被拒绝；两次重置独立验证口令替换 |
| 默认管理员启动检查 | 未设置口令 401；设置口令重启 200；更换启动口令再重启：原口令 200、新口令 401 |

指标未初始化单独用 Go `httptest` 观察，不在正常性 HTTP 语料中。仅覆盖身份范围；不声称完成数据库历史迁移、.NET 行为等价或 WebSocket 验收。

## .NET 10 身份切片（任务 8）

在 `backend-dotnet` 目录使用 SDK `10.0.401`（`global.json` 的 `10.0.100` + `latestFeature`）。差分运行目标为全新、空的临时 PostgreSQL 数据库；凭据和加密密钥只通过进程环境传递。

| 门槛 | 结果 |
|---|---|
| `dotnet build AiCs.slnx -c Release --no-restore` | 通过；0 警告、0 错误 |
| Domain tests | 15/15 通过，0 失败，0 跳过 |
| Application tests | 24/24 通过，0 失败，0 跳过 |
| API contract tests | 64/64 通过，0 失败，0 跳过；包含时间戳毫秒精度和未授权响应 Content-Type 回归断言 |
| Infrastructure integration tests | 47/48 通过，1 失败，0 跳过 |
| 全部 .NET 测试 | 150/151 通过，1 失败，0 跳过 |
| .NET 身份差分 | 112 个场景、22 个方法/路径组合、0 差异 |
| 受控健康宿主差分 | 6 个场景、4 个方法/路径组合、0 差异 |
| `go test -count=1 -json ./...` | 通过；2 个 Go 测试通过，其余包无测试文件 |

身份切片当时唯一全量测试失败为 `PostgreSqlEventStoreTests.InitializesAnEmptyProjectionAndAppendsEventsWithOptimisticConcurrency`：全量运行断言空投影时观察到 33 个既有用户；同一测试单独过滤运行通过 1/1。后续聊天切片已隔离测试数据库，复验见下。

已映射身份 API 的根路径和 `/api` 路径，包括登录/登出、管理员用户与客服资料端点。健康差分仅由测试宿主注入 fake 完成；生产 API 尚未接入真实 `IRetrievalHealth`，4 条健康/指标路由仍未验收。头像/Supabase Storage、AI 配置转移、MEAI、Pgvector/RAG 及其他 Go 后端域仍未实现；WebSocket 由后续独立切片实现，量化结果见本账末尾；C01/C02/C03 仅部分覆盖。

## 人工聊天 HTTP 核心（Task 8–9）

参照：[锁文件](./reference-lock.json) 中 Go `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`（backend tree `24b57d5c8208051321f30f5e186e53d25033b022`），Compendium `c638eb2f2872335f4effcad4d7baabe2d81a1996`。实测 SDK 10.0.401，UTC+08:00。

| 检查 | 实测结果 |
|---|---|
| Release 构建，警告视为错误 | 0 警告、0 错误 |
| .NET 全量测试 | 198 执行、198 通过、0 失败、0 跳过（领域 29、应用 31、API 70、基础设施 68） |
| 空投影回归 | 独立数据库，全量通过；另行过滤 1/1 通过 |
| Python 默认测试 | 23 项，18 通过、0 失败、5 项环境开关跳过；另启聊天和健康开关 3/3 通过，含失败脱敏 |
| Go 自比较：auth,users,profile,health,conversations | 136 场景、38 个方法/路径组合、0 差异 |
| Go 自比较：以上再加 messages | 158 场景、44 个方法/路径组合、0 差异 |
| .NET 生产 API：auth,users,profile,conversations,messages | 152 场景、40 个方法/路径组合、0 差异 |

各行独立统计，不相加。生产 API 使用单个全新 PostgreSQL 17.4 实例，`profile` 在两次前缀回放之间清理用户。152 个场景中身份占 112 个，聊天占 40 个（会话 9、消息 11，各执行两遍）。逐项核对预期的 `case` 前缀、方法及路径；聊天语料使用令牌占位符，未发现原始凭据。运行结束未发现残留测试 API 或运行中的测试数据库容器。

在仓库根目录复验（先按[后端说明](../backend-dotnet/README.md)准备依赖及参照环境）：

```powershell
Push-Location .\backend-dotnet
try {
    dotnet build AiCs.slnx -c Release -warnaserror
    dotnet test AiCs.slnx -c Release --no-build
} finally { Pop-Location }
python -B -m unittest -v porting.test_identity_diff
pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Verify -Suite auth,users,profile,health,conversations
pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Verify -Suite auth,users,profile,health,conversations,messages
dotnet .\backend-dotnet\tests\AiCs.Api.DifferentialTestHost\bin\Release\net10.0\AiCs.Api.DifferentialTestHost.dll --chat
```

**零差异仅指固定语料。** AI 模式、AI 模型列表及内部知识库会话未实现，权限检查通过后返回 501；未知非空模式返回 400，而 Go 可接受任意模式。已登录但无 `chat` 权限的非管理员以访客身份发消息必须提供该会话的有效访客令牌，不得冒充客服。未接入可选 XDB 地理查询；数字搜索样例不能证明重音排序等价。历史 MySQL 导入、上传、邮件、自动关闭及 UI 不在本 HTTP 切片验收范围；实时通信由下方独立切片验收。

## .NET 10 认证 WebSocket 实时链路（独立切片）

独立实时切片实现了认证的 `/ws`、`/api/ws` 路由、本机在线状态与 typing 事件，以及可选 Redis Pub/Sub 中继。WebSocket 行为由契约测试验证，不计入 HTTP 差分语料。

| 验收项 | 实测结果 |
|---|---|
| Release 方案构建 | 0 警告、0 错误 |
| .NET 全量测试 | 执行 222、通过 222、失败 0、跳过 0（Domain 29、Application 31、Infrastructure Integration 77、API Contract 85） |
| WebSocket 契约专项测试 | 10/10 通过 |
| Redis 中继专项测试 | 5/5 通过 |
| 实时链路合并专项测试 | 15/15 通过 |
| Python 差分运行器测试 | 23 项，18 通过、0 失败、5 项环境门控跳过 |
| 生产聊天 HTTP 差分宿主 | 152 场景、40 个方法/路径组合、0 差异 |

HTTP 差分结果保持不变，不代表 WebSocket 覆盖率。Python 套件的 5 项跳过需要 Docker/Go 参照夹具或单独启用差分宿主；本次已直接运行生产聊天差分宿主。

已批准的实时链路差异与限制：

- 非管理员客服以客服身份连接时必须具备 `chat` 权限。
- 在线客服列表仍是节点本地状态。
- Redis Pub/Sub 尽力而为，不重放断连期间漏掉的消息；未配置或 Redis 不可用时，本机实时投递仍继续工作。

## AI/MEAI 差分与验收（Task 7）

固定 Go commit/tree 与 Compendium commit 未变。最新完整 Go 录制结果为 **240 个场景、60 个方法/路径组合、0 个 Go 自比较差异**。AI 组有 41 个规范场景（配置 15、提示词 9、聊天 17），根路径和 `/api` 各执行一次，共 82 个场景结果；三个 AI 组分别覆盖 6、5、7 个方法/路径组合，去重后 AI 路由为 30 个组合。期望语料 API-key 字段扫描为 0；录制和 .NET 回放均只使用临时凭据及新建本地 PostgreSQL 17.4 数据库。

第一次 Go `Record` 曾以 `pinned Go build` 失败退出。后续按原样检查固定 Go 树，并以 `prepare_go` 的归档和构建环境单独复现，用户报告构建成功（12.1 秒），随后同一完整 `Record` 成功。没有改动 Go 版本、fixture、固定引用或 Go 源码；故障原因未知，仅确认不可复现。

覆盖复核发现创建时发送 `is_active:false` 并未可靠地产生 inactive 配置。现已增加显式 PUT 禁用、GET 回读及两处公开模型列表排除断言。新增场景后，录制器初次因本地缺少固定 `mysql:8.4.7` 镜像退出；恢复该镜像并确认其 image ID 与 fixture 锁定值一致后，完整 `Record` 成功。

| 门槛 | Task 7 实测 |
|---|---|
| `dotnet build backend-dotnet\AiCs.slnx -c Release` | 通过；0 警告、0 错误（SDK 11.0.100） |
| `dotnet test backend-dotnet\AiCs.slnx -c Release` | 执行 290；通过 289、失败 1、跳过 0。Domain 48/48；Application 36/37；API Contract 103/103；Infrastructure Integration 102/102 |
| 全量 .NET 基线 | 唯一失败仍是 `ConversationCommandServiceTests.InvalidInitializationIsRejected(visitorId: 7, mode: "ai", code: "conversation.ai.unsupported")`，与 Task 6 基线相同；按用户决定保留，不修无关测试 |
| `python -B -m unittest -v porting.test_identity_diff` | 29 项；通过 24、失败 0、跳过 5 |
| `PromptSettingsContractTests` | 5/5 通过；包含缺少 `prompts` 权限时两种路由前缀返回 Go 错误，以及持有该权限的非管理员仍被拒绝 |
| AI 配置 CRUD 契约 `ConfigurationCrudUsesGoFieldsAndSettingsPermission` | 2/2 通过；覆盖 PUT 保存 `is_active:false`（根路径与 `/api`） |
| 公开模型过滤契约 `PublicModelRouteFiltersByTypeVisibilityAndActivity` | 2/2 通过；覆盖 inactive 配置不出现在公开列表（根路径与 `/api`） |
| 最新 Go `Record` | 240 个场景、60 个方法/路径组合、0 自比较差异 |
| 健康差分宿主门控 `AICS_HEALTH_HOST_INTEGRATION=1` | `DifferentialHealthHostTests` 1/1 通过 |
| Task 7 完整生产 API Verify（包含 `health`） | 在首个 `health-ok` 请求 `GET /health` 收到 404 非 JSON 后终止；生产 API 未注册 `IRetrievalHealth`。受控健康宿主结果不等于生产健康路由已实现 |
| 当前语料的生产 API Verify（不含 `health`） | 234 个场景执行、56 个方法/路径组合；90 个原始差异，全为已认可的 C07/C09，未批准差异为 0 |

当前 234 场景回放使用临时 loopback .NET API、全新 PostgreSQL 和随机凭据完成；inactive 配置覆盖与 C13 修复均没有引入新差异。90 项原始差异分布为：`ai-chat-need-web-search` 40 项及 `ai-chat-messages-after-search` 2 项属于既有 **C07**；`ai-prompt-defaults` 和 `ai-prompt-after-update` 各 24 项属于 **C09**。C13 的两个 403 正文差异已消失；`differences.jsonl` 保留其已解决记录，不用忽略规则。严格 verifier 仍因原始 C07/C09 差异返回非零，但本次 no-health 范围的零未批准差异门槛已满足。C08、C10、C11、C12 记录的是异步生成历史、持久租约、通知顺序及配置捕获语义，由对应 .NET 测试覆盖，不是同步 HTTP 语料的新增差异。

**Task 7 的 no-health 零未批准差异门槛已通过。** 生产 `/health` 的 404 仍按既定决定保留，不扩展 .NET API；完整 .NET 测试仍有一个用户已批准保留的 Task 6 基线失败。默认 Python 套件跳过的 5 项环境门控为：差分聊天宿主两项、独立健康宿主一项、Go fixture 自比较及语料变异两项。健康宿主门控已单独通过；聊天宿主专用 Python 门控未启用。另新增 AI-chat suite 先决条件：必须连同 `auth,ai-configs,conversations,messages` 运行，避免跳过前置消息时产生动态消息别名漂移；对应测试先观察到 6 次无效 HTTP 请求（RED），加校验后零请求拒绝并通过（GREEN）。

## 知识库管理（2027-01-02）

| 验收项 | 实测结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| .NET Release 测试 | 322 项，通过 321、失败 1、跳过 0。Domain 55/55、Application 43/44、API Contract 117/117、Infrastructure Integration 106/106。唯一失败仍为上文已批准保留的 `InvalidInitializationIsRejected`（AI 模式） |
| Python `porting.test_identity_diff` | 启用 `AICS_KB_DIFFERENTIAL=1` 和 `AICS_CHAT_DIFFERENTIAL=1`，37 项，通过 34、失败 0、跳过 3（健康宿主及两项 Go fixture 测试）。与 Go 并行时两个 AI 预检子用例超时，单独完整重跑通过，未放宽超时 |
| 固定 Go 自比较 `-Mode Verify` | 312 个场景、76 个方法/路径组合，0 差异。知识库组每个前缀 36 个场景，合计 72 个场景、24 个方法/路径组合 |
| .NET 差分宿主 `--knowledge-bases` | 全新 PostgreSQL 和临时 API，`auth,knowledge-bases` 共 84 个场景、24 个方法/路径组合。严格 Verify 退出码 **1**，24 条原始诊断，均属 C14，未登记差异 0 |

**C14 仍未解决。** 根路径与 `/api` 各有三个场景不同：关闭、恢复全局配置时 Go 返回 200，.NET 返回空 404；关闭后客服访问知识库时 Go 返回 403，.NET 返回 200。管理员访问一致。每个差异场景有 4 条诊断（状态由场景和基线各检查一次，另有两条响应差异）。仅当同一前缀的关闭请求已返回空 404，回放才允许已标记的恢复请求也以空 404 参与比较；不忽略任何差异。
