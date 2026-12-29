# AI-CS .NET 10 基础设施与身份模块实施计划

> **供智能体执行：** 必须使用 `subagent-driven-development`（推荐）或 `executing-plans`，按任务逐项实施。步骤使用 `- [ ]` 复选框跟踪。

**目标：** 构建可运行的 .NET 10 Host，并在 Compendium PostgreSQL 事件存储上完成第一批行为兼容的身份能力：持久化投影、加密用户事件、密钥擦除、登录令牌、权限、用户与个人资料 API。

**架构：** 在 `backend-dotnet/` 新建独立解决方案，不改动 Go 后端和 Next.js 前端。Compendium PostgreSQL 事件存储是唯一业务写入真相，用户表是可重建投影。单站点身份命令共享一条有序事件流，每位用户仍有独立的状态版本和数据加密密钥（DEK）。本阶段交付登录/登出、管理员用户管理、本人资料和内部就绪检查；业务健康与指标接口先验证契约，真实依赖验收归入 RAG 计划。聊天、WebSocket、头像、AI、Supabase Storage 与 Pgvector 留待后续计划。

**技术栈：** .NET 10 / ASP.NET Core、C#；Compendium Core/Application/Abstractions/Infrastructure `1.0.5-preview.8`；Compendium PostgreSQL adapter `1.0.2`；PostgreSQL/Npgsql `9.0.4`；`BCrypt.Net-Next` `4.2.0`；xUnit `2.9.3`；Testcontainers PostgreSQL `4.15.0`。

## 全局约束

- Go 行为参照：`geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`。
- Compendium API 参照：`E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`。依赖已发布的 NuGet 包，不引用本地 Compendium checkout 项目；不得假设已发布的 `1.0.5-preview.8` 与该 checkout 的代码完全相同。
- 目标框架 `net10.0`；SDK 固定为 `10.0.100`，并设置 `rollForward: latestFeature`。
- 固定 `Compendium.Adapters.PostgreSQL` `1.0.2`、`Compendium.Adapters.Supabase` `1.1.0-preview.4`、`Compendium.Adapters.Pgvector` `1.0.0-preview.0` 和 `Microsoft.Extensions.AI` `11.1.0`。本计划只使用 PostgreSQL；Supabase、Pgvector 和 MEAI 留给后续计划。
- 后续 AI 计划使用 `Microsoft.Extensions.AI` 接入聊天和 Embedding；不把 `Compendium.Abstractions.AI` 作为这些能力的主抽象。
- bcrypt 成本使用与 Go 兼容的 `10`；不得存储明文密码。
- 必须配置 `ENCRYPTION_KEY`：只接受 64 个有效十六进制字符（解码为 32 字节）或恰好 32 个 UTF-8 字节。AES 使用归一化后的 32 字节值；兼容 Go WebSocket token 的 HMAC 使用原始 UTF-8 字节。
- 本阶段实现的所有端点均须保留根路径和 `/api` 两套路由、Go JSON 字段名、中文错误消息、状态码及令牌行为。
- 业务事件是权威数据；投影、投影收据和 checkpoint 均可重建。不得引入按请求变化的多租户语义。
- 不导入 MySQL/Milvus 历史数据，不使用真实 Supabase 凭据，不改写前端，不实现 WebSocket/聊天，不做无关清理。
- 开启 `TreatWarningsAsErrors`。Release 构建必须零警告、零错误；每个执行的测试套件至少运行一个测试。

## 文件与组件职责

| 路径 | 职责 |
|---|---|
| `porting/00-reference.md` | 记录已批准的两个参照 commit、包版本、范围和每次开工前检查的规则。 |
| `porting/01-baseline.md` | 记录身份/健康检查路由和行为，包含源代码位置及基线用例。 |
| `porting/reference-lock.json`、`porting/corpus/`、`porting/Invoke-IdentityDiff.ps1` | 固定参照，录制 Go 响应并对 .NET 重放相同场景。 |
| `porting/differences.jsonl` | 保存设计规格中已批准的 C01-C04 机器可读差异。 |
| `porting/02-differences.md` | 差异账本的人类可读版本。 |
| `porting/03-acceptance.md` | 记录基础设施/身份模块的构建、测试和剩余风险。 |
| `backend-dotnet/global.json`、`NuGet.Config`、`Directory.Build.props`、`Directory.Packages.props`、`AiCs.slnx` | 独立 SDK、包源、编译策略、集中版本管理和解决方案。 |
| `backend-dotnet/src/AiCs.Domain/` | 用户聚合、领域事件、权限规则和受保护事件载荷类型。 |
| `backend-dotnet/src/AiCs.Application/` | 用户命令/查询、认证与删除端口、结果和错误契约。 |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/` | PostgreSQL 事件存储注册、SQL migrations、用户投影、收据和投影 worker。 |
| `backend-dotnet/src/AiCs.Infrastructure/Security/` | 严格密钥解析、每用户 DEK 包装、事件载荷加密和密钥擦除。 |
| `backend-dotnet/src/AiCs.Api/` | ASP.NET Core 组合根、认证方案、控制器、配置验证和健康检查端点。 |
| `backend-dotnet/tests/AiCs.Domain.Tests/` | 不依赖外部服务的权限和用户状态测试。 |
| `backend-dotnet/tests/AiCs.Application.Tests/` | 密码、令牌和命令行为测试。 |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/` | 使用 Testcontainers 验证 PostgreSQL 事件存储、投影、加密和擦除。 |
| `backend-dotnet/tests/AiCs.Api.ContractTests/` | 使用真实 PostgreSQL 测试容器验证 HTTP 形状、状态码和鉴权。 |
| `backend-dotnet/README.md` | 本地运行、必需配置、migration 和测试说明。 |

## 任务 1：锁定参照并记录身份行为基线

**文件：**
- 新建：`porting/00-reference.md`
- 新建：`porting/01-baseline.md`
- 新建：`porting/differences.jsonl`
- 新建：`porting/02-differences.md`
- 新建：`porting/03-acceptance.md`
- 新建：`porting/reference-lock.json`、`porting/Invoke-IdentityDiff.ps1`
- 新建：`porting/corpus/auth/scenarios.jsonl`、`porting/corpus/users/scenarios.jsonl`、`porting/corpus/profile/scenarios.jsonl`、`porting/corpus/health/scenarios.jsonl`
- 生成：上述四个目录各自的 `go.expected.jsonl`。

**接口：**
- 输入：已批准的规格 `docs/superpowers/specs/2026-12-22-ai-cs-dotnet10-port-design.md`。
- 输出：明确的参照账本和身份端点清单，供后续所有任务使用。

- [ ] **步骤 1：确认两个固定 commit 存在**

在 PowerShell 中运行：

```powershell
git -C E:\GitHub\AI-CS cat-file -e "19b298db1d7e47f5532ddcea6051c2e9e3f2988d^{commit}"
git -C E:\GitHub\Compendium cat-file -e "c638eb2f2872335f4effcad4d7baabe2d81a1996^{commit}"
git -C E:\GitHub\AI-CS diff --quiet 19b298db1d7e47f5532ddcea6051c2e9e3f2988d -- backend
```

预期：三个命令均以 `0` 退出。如果 commit 不存在，或当前 Go `backend` 与批准参照不同，停止实施并请求明确的新参照；不得静默改用当前 `HEAD`。

- [ ] **步骤 2：记录路由和行为基线**

在 `porting/01-baseline.md` 中，记录以下 Go 路由在根路径和 `/api` 前缀下各自注册：

```text
GET  /health
GET  /health/metrics
POST /login
POST /logout
GET  /admin/users
GET  /admin/users/{id}
POST /admin/users
PUT  /admin/users/{id}
DELETE /admin/users/{id}
PUT  /admin/users/{id}/password
POST /admin/agents
GET  /agent/profile/{user_id}
PUT  /agent/profile/{user_id}
```

记录行为依据文件：`backend/router/router.go`、`backend/controller/auth_controller.go`、`backend/controller/admin_controller.go`、`backend/controller/profile_controller.go`、`backend/controller/health_controller.go`、`backend/service/auth_service.go`、`backend/service/user_service.go`、`backend/service/profile_service.go`、`backend/service/permissions.go`、`backend/middleware/agent_auth.go`、`backend/utils/ws_token.go`。

基线用例至少包括：登录字段缺失/无效；用户名或密码错误；用户名大小写和重音字符的比较/唯一性规则（Go MySQL 使用 `utf8mb4_unicode_ci`）；根路径与 `/api` 路由等价；Bearer、`X-Agent-Token` 和 `ws_token` 的优先级；忽略 `X-User-Id`；用户管理仅管理员可访问；资料接口只能访问本人 ID；默认角色/权限；管理员默认权限；密码更新规则；登出不撤销 token；默认管理员启动逻辑；健康检查状态/错误 JSON；指标服务未初始化时的 JSON；`created_at`/`updated_at` 时间戳线路格式。

- [ ] **步骤 3：建立可执行的差分基线（P1-03）**

将两条完整 SHA 和 `git rev-parse 19b298db1d7e47f5532ddcea6051c2e9e3f2988d:backend` 的树指纹写入锁文件。脚本每次运行先核对锁、参照工作树和未跟踪的 Go 源文件；使用固定版本的干净参照，不以当前分支 HEAD 更新锁。以下脚本命令均在仓库根目录运行。

脚本只接受隔离的本地测试实例。Go 使用空 MySQL，.NET 使用空 PostgreSQL，时区、临时管理员、测试密钥与依赖模拟场景相同。每轮重置测试实例，按顺序执行登录、创建、查询、修改、改密、删除、删除后访问及登出；两套前缀使用独立数据。密码和密钥运行时注入，令牌只在内存中传递。输入示例：

```json
{"case":"login-empty","method":"POST","path":"/login","body":{}}
{"case":"admin-no-token","method":"GET","path":"/admin/users"}
```

```powershell
.\porting\Invoke-IdentityDiff.ps1 -Mode Record -BaseUri http://127.0.0.1:18080
.\porting\Invoke-IdentityDiff.ps1 -Mode Verify -BaseUri http://127.0.0.1:18080
```

仅 `Record` 写入参照结果。`Verify` 按用例、方法和实际路径逐项比较状态码、内容类型、JSON 字段集合、类型、值及数组顺序，区分缺失、空值和 `null`。动态 ID 先验证为正整数再按创建顺序绑定，时间先验证格式、时区、精度和先后关系；令牌先验签并核对用户、24 小时有效期与 `ws_token_exp`，再替换动态值。另用合成数据生成固定时间的 Go HMAC 和 bcrypt 样例，禁止录入实际凭据。输出每个差异的用例、JSON 路径和脱敏值。

验收：13 个方法/路径组合 × 2 个前缀全部录制，Go 自比差异为零。用副本分别改动状态码、删除字段、将数字改为字符串并删除一条用例，四次验证都必须非零退出。空语料、未执行用例、网络失败也必须报错，不能自动重录。

- [ ] **步骤 4：写入已批准的 C01-C04 差异**

在 `porting/differences.jsonl` 中每行写入一个 JSON 对象。字段必须包括 `id`、`what`、`cause`、`decision` 和 `test`；决策必须与已批准规格一致：

```json
{"id":"C01","what":"Go AES 只接受 32 字节原文，否则使用硬编码 fallback；README 则记录 64 位 hex。","cause":"实现与文档格式不一致，fallback 会掩盖密钥缺失或格式错误。","decision":".NET 必须配置 ENCRYPTION_KEY，接受 64 位 hex 或 32 字节 UTF-8 原文；WebSocket HMAC 继续使用原始 UTF-8 字节。","test":"EncryptionKeyOptionsTests 和 AgentTokenServiceTests"}
{"id":"C02","what":"Go 硬删除用户记录，而事件源不可变。","cause":"仅删除投影会使用户 PII 仍能从用户事件恢复。","decision":"敏感用户事件载荷使用每用户 DEK 加密；删除时销毁包装 DEK 并清除投影，只保留不可识别的事件元数据。","test":"UserErasureIntegrationTests"}
{"id":"C03","what":"Go 在提交后使用 goroutine 执行副作用，进程退出可能导致副作用丢失。","cause":"Go 路径没有持久消费者 checkpoint。","decision":"使用持久、幂等的事件投影消费者，保持用户可见的 HTTP 事件形状不变。","test":"UserProjectionRestartTests"}
{"id":"C04","what":"新环境不导入 MySQL 或 Milvus 历史数据。","cause":"已批准目标是全新的 Supabase/PostgreSQL 部署。","decision":"初始化空投影并只写入新事件，不承诺旧 ID 或历史数据连续性。","test":"PostgreSqlEventStoreTests"}
```

根据这些记录生成 `porting/02-differences.md`，并在 `porting/03-acceptance.md` 中记录两个固定 commit 和本计划的测试命令。

- [ ] **步骤 5：确认基线没有引入未经批准的行为变更**

运行：

```powershell
git -C E:\GitHub\AI-CS status --short
```

预期：仅新增本任务列出的账本、锁、脚本及脱敏语料，不改变 Go 或前端代码。

- [ ] **步骤 6：提交参照与基线账本**

```powershell
git add porting
git commit -m "docs: lock AI-CS porting baseline" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 2：创建独立的 .NET 10 解决方案

**文件：**
- 新建：`backend-dotnet/global.json`
- 新建：`backend-dotnet/NuGet.Config`
- 新建：`backend-dotnet/Directory.Build.props`
- 新建：`backend-dotnet/Directory.Packages.props`
- 新建：`backend-dotnet/AiCs.slnx`
- 新建：`backend-dotnet/src/AiCs.Domain/AiCs.Domain.csproj`
- 新建：`backend-dotnet/src/AiCs.Application/AiCs.Application.csproj`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/AiCs.Infrastructure.csproj`
- 新建：`backend-dotnet/src/AiCs.Api/AiCs.Api.csproj`
- 新建：`backend-dotnet/tests/AiCs.Domain.Tests/AiCs.Domain.Tests.csproj`
- 新建：`backend-dotnet/tests/AiCs.Application.Tests/AiCs.Application.Tests.csproj`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/AiCs.Infrastructure.IntegrationTests.csproj`
- 新建：`backend-dotnet/tests/AiCs.Api.ContractTests/AiCs.Api.ContractTests.csproj`

**接口：**
- 输入：全局约束中的 SDK 与包版本。
- 输出：可构建的 `AiCs.slnx`。项目依赖方向：Domain → Compendium Core；Application → Domain/Compendium Abstractions；Infrastructure → Application/Compendium Infrastructure/PostgreSQL adapter；API → Application/Infrastructure。

- [ ] **步骤 1：生成项目骨架**

在 `E:\GitHub\AI-CS` 运行：

```powershell
New-Item -ItemType Directory -Force backend-dotnet | Out-Null
Set-Location backend-dotnet
dotnet new sln --name AiCs --format slnx
dotnet new classlib --name AiCs.Domain --output src\AiCs.Domain --framework net10.0
dotnet new classlib --name AiCs.Application --output src\AiCs.Application --framework net10.0
dotnet new classlib --name AiCs.Infrastructure --output src\AiCs.Infrastructure --framework net10.0
dotnet new webapi --name AiCs.Api --output src\AiCs.Api --framework net10.0 --use-controllers --no-openapi
dotnet new xunit --name AiCs.Domain.Tests --output tests\AiCs.Domain.Tests --framework net10.0
dotnet new xunit --name AiCs.Application.Tests --output tests\AiCs.Application.Tests --framework net10.0
dotnet new xunit --name AiCs.Infrastructure.IntegrationTests --output tests\AiCs.Infrastructure.IntegrationTests --framework net10.0
dotnet new xunit --name AiCs.Api.ContractTests --output tests\AiCs.Api.ContractTests --framework net10.0
```

将八个项目添加到 `AiCs.slnx`，按上面的依赖方向添加项目引用。首次构建通过后，删除模板 API、占位类和示例测试。

- [ ] **步骤 2：固定 SDK、公开 NuGet 源和编译策略**

`global.json` 使用以下内容：

```json
{
  "sdk": {
    "version": "10.0.100",
    "rollForward": "latestFeature"
  }
}
```

`NuGet.Config` 使用以下内容，不得包含凭据：

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
</configuration>
```

`Directory.Build.props` 使用以下内容：

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
  </PropertyGroup>
</Project>
```

在 `Directory.Packages.props` 设置 `ManagePackageVersionsCentrally=true`。不得添加私有包源或凭据。

- [ ] **步骤 3：添加集中管理的包版本**

在 `Directory.Packages.props` 固定以下版本：

```xml
<PackageVersion Include="BCrypt.Net-Next" Version="4.2.0" />
<PackageVersion Include="Compendium.Abstractions" Version="1.0.5-preview.8" />
<PackageVersion Include="Compendium.Application" Version="1.0.5-preview.8" />
<PackageVersion Include="Compendium.Core" Version="1.0.5-preview.8" />
<PackageVersion Include="Compendium.Infrastructure" Version="1.0.5-preview.8" />
<PackageVersion Include="Compendium.Adapters.PostgreSQL" Version="1.0.2" />
<PackageVersion Include="Compendium.Adapters.Pgvector" Version="1.0.0-preview.0" />
<PackageVersion Include="Compendium.Adapters.Supabase" Version="1.1.0-preview.4" />
<PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.AI" Version="11.1.0" />
<PackageVersion Include="Microsoft.NET.Test.Sdk" Version="18.10.1" />
<PackageVersion Include="Microsoft.Extensions.Caching.Abstractions" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Caching.Memory" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.DependencyInjection" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Hosting" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Hosting.Abstractions" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Http" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Logging" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="10.0.13" />
<PackageVersion Include="Microsoft.Extensions.Options" Version="10.0.13" />
<PackageVersion Include="Npgsql" Version="9.0.4" />
<PackageVersion Include="Testcontainers.PostgreSql" Version="4.15.0" />
<PackageVersion Include="xunit" Version="2.9.3" />
<PackageVersion Include="xunit.runner.visualstudio" Version="4.0.0" />
```

每个项目只添加自己实际使用的 `PackageReference`。本身份切片不得引用 MEAI、Supabase Storage 或 Pgvector。

- [ ] **步骤 4：验证还原、构建和非空测试运行**

在 `E:\GitHub\AI-CS\backend-dotnet` 运行：

```powershell
dotnet restore AiCs.slnx --configfile NuGet.Config
dotnet build AiCs.slnx -c Release --no-restore
dotnet test AiCs.slnx -c Release --no-build
```

预期：从公开 NuGet 源成功还原；Release 构建零警告、零错误；xUnit 至少运行一个测试。模板分析器警告必须先清理再继续。

- [ ] **步骤 5：提交可构建的解决方案**

```powershell
git add backend-dotnet
git commit -m "build: scaffold .NET 10 backend solution" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 3：接入 PostgreSQL 事件存储、迁移和通用顺序投影

**文件：**
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/DatabaseInitializer.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/SqlMigrationRunner.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/Migrations/0001_identity_foundation.sql`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/OrderedProjectionWorker.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/ProjectionBarrier.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs`
- 修改：`backend-dotnet/src/AiCs.Infrastructure/AiCs.Infrastructure.csproj`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/PostgreSqlEventStoreTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/OrderedProjectionTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/UsernameCollationIntegrationTests.cs`

**接口：**
- 输入：Compendium `IEventStore.AppendEventsAsync(aggregateId, events, expectedVersion, ct)`、`GetVersionAsync(aggregateId, ct)` 和 `GetEventsAsync(aggregateId, fromVersion, ct)`（起始版本包含在内）。
- 输出：`AddAiCsInfrastructure(...)`、`DatabaseInitializer.InitializeAsync(ct)`、按流顺序处理事件的后台服务和 `Task<Result> ProjectionBarrier.WaitAsync(string streamId, long version, CancellationToken ct)`。本任务只用测试事件和测试投影，不依赖任务 5 的用户类型（P1-04）。

- [ ] **步骤 1：先写事件存储集成测试**

创建 Testcontainers PostgreSQL fixture 和一个已注册的 `DomainEventBase` 测试事件。断言：全新数据库的用户投影为空且不含旧 MySQL/Milvus 数据；预期版本为 `0` 的首次 append 成功；再次以过期的预期版本 `0` append 失败；读取结果包含已提交事件且顺序正确。

还要验证应用是单站点：不带请求 tenant 也能写入和读取。如果发布版 adapter 强制要求 tenant context，则使用对所有操作都固定不变的产品级 context；不得从 HTTP 请求导出 tenant，也不得因此引入多租户行为。

运行：

```powershell
dotnet test tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~PostgreSqlEventStoreTests
```

预期：在 PostgreSQL 注册和初始化完成前测试失败。

- [ ] **步骤 2：注册 adapter 并显式允许事件类型**

在 `DependencyInjection.cs` 中通过 `AddPostgreSqlEventStore(options => ...)` 配置发布版 adapter，使用 `Postgres` 连接字符串并设置 `AutoCreateSchema=true`。如果 adapter 没有注册，则注册唯一的 `EventTypeRegistry` 和 `SecureEventDeserializer`；随后显式注册每个应用事件类型。单站点产品不得调用 `AddCompendiumMultitenancy()`。

`Program.cs` 从 `builder.Configuration.GetConnectionString("Postgres")` 读取 `ConnectionStrings__Postgres`。`DatabaseInitializer.InitializeAsync` 解析 `PostgreSqlEventStore`、调用 `InitializeSchemaAsync` 并检查 `Result`。失败时记录诊断并终止启动；只有成功后才应用自己的 SQL 迁移。

- [ ] **步骤 3：添加版本化身份 schema**

`0001_identity_foundation.sql` 创建以下表和序列：

```sql
CREATE SEQUENCE IF NOT EXISTS user_id_seq;

CREATE COLLATION IF NOT EXISTS app_username_ci (
    provider = icu,
    locale = 'und-u-ks-level1',
    deterministic = false
);

CREATE TABLE IF NOT EXISTS users (
    id bigint PRIMARY KEY,
    username text COLLATE app_username_ci NOT NULL UNIQUE,
    password_hash text NOT NULL,
    role text NOT NULL,
    permissions jsonb NOT NULL DEFAULT '[]'::jsonb,
    avatar_url text NOT NULL DEFAULT '',
    nickname text NOT NULL DEFAULT '',
    email text NOT NULL DEFAULT '',
    receive_ai_conversations boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    aggregate_version bigint NOT NULL
);

CREATE TABLE IF NOT EXISTS aggregate_data_keys (
    aggregate_type text NOT NULL,
    aggregate_id text NOT NULL,
    wrapped_key bytea NOT NULL,
    wrap_nonce bytea NOT NULL,
    wrap_tag bytea NOT NULL,
    key_version smallint NOT NULL,
    created_at timestamptz NOT NULL,
    PRIMARY KEY (aggregate_type, aggregate_id)
);

CREATE TABLE IF NOT EXISTS projection_cursors (
    projection_name text NOT NULL,
    stream_id text NOT NULL,
    stream_version bigint NOT NULL DEFAULT 0 CHECK (stream_version >= 0),
    PRIMARY KEY (projection_name, stream_id)
);

CREATE TABLE IF NOT EXISTS projection_event_receipts (
    projection_name text NOT NULL,
    event_id uuid NOT NULL,
    stream_id text NOT NULL,
    stream_version bigint NOT NULL,
    UNIQUE (projection_name, stream_id, stream_version),
    PRIMARY KEY (projection_name, event_id)
);

CREATE TABLE IF NOT EXISTS app_schema_migrations (
    version text PRIMARY KEY,
    applied_at timestamptz NOT NULL
);
```

Go MySQL 使用 `utf8mb4_unicode_ci`。在 `UsernameCollationIntegrationTests` 中对照固定 Go 行为样例，验证 PostgreSQL ICU collation 对大小写/重音的比较和唯一性；若该 locale 与参照结果不一致，先调整 collation，再继续身份实现。

每个应用 migration 都必须在 PostgreSQL transaction 中执行；只有成功后才能把版本写入 `app_schema_migrations`。将 SQL 作为 Infrastructure assembly 的 embedded resource。

- [ ] **步骤 4：实现幂等投影与重启恢复测试**

**唯一投影写入口（P0-03）：** 只有 `OrderedProjectionWorker` 可以写投影。每个投影/流组合先幂等初始化游标为 0。每次开启 Npgsql 事务，以 `SELECT ... FOR UPDATE` 锁定对应游标行，设当前版本为 `v`，读取从 `v+1` 开始的事件。按流版本逐条应用；仅当已提交收据的流、版本和事件 ID 全部匹配时才允许重复投递。缺号、同版本不同事件、未知类型和解密失败均回滚并报警，不跨过故障位置。

在同一事务内更新投影、写收据并将游标从 `v` 推进到 `v+1`，检查受影响行数恰为 1。应用游标是唯一进度记录，不使用另一个独立提交的 checkpoint。命令只追加事件并等待 `WaitAsync` 从数据库读到已提交游标达到目标版本；不得同步写投影。等待超时或取消须区分“已追加、投影未确认”和“追加失败”，不得重复追加或报告成功。

`OrderedProjectionTests` 用独立测试流验证双实例竞争、重复、乱序、版本缺口和提交前崩溃。分别在写投影、写收据、推进游标后注入异常，确认三者同时回滚；提交后丢失通知时，等待者仍能从持久游标确认进度。

- [ ] **步骤 5：运行 PostgreSQL 定向测试并提交**

运行：

```powershell
dotnet test tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~PostgreSqlEventStoreTests|FullyQualifiedName~OrderedProjectionTests|FullyQualifiedName~UsernameCollationIntegrationTests"
```

预期：所有测试在真实 PostgreSQL 容器中通过，覆盖乐观并发和重复投递。

```powershell
git add backend-dotnet
git commit -m "feat: add PostgreSQL event and projection foundation" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 4：实现严格密钥解析、DEK 包装和擦除

**文件：**
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Security/EncryptionKeyOptions.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Security/IAggregateDataKeyStore.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Security/PostgreSqlAggregateDataKeyStore.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Security/IEventPayloadProtector.cs`
- 新建：`backend-dotnet/src/AiCs.Domain/Users/Events/ProtectedPayload.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Security/AesGcmEventPayloadProtector.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/EncryptionKeyOptionsTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/WrappedDataKeyIntegrationTests.cs`

**接口：**
- 输入：任务 3 的 `aggregate_data_keys` 和已批准的 C01/C02 行为。
- 输出：启动时验证的 `EncryptionKeyOptions`、`IAggregateDataKeyStore` 和有版本号的 AES-256-GCM 载荷保护器。

- [ ] **步骤 1：先写密钥格式和密码学擦除测试**

测试必须断言：

1. 64 个有效 hex 字符解码为恰好 32 个 key bytes。
2. 恰好 32 个非 hex UTF-8 字节原样接受。
3. 缺失密钥、31 字节、33 字节以及格式错误的 64 字符 hex 均无法通过启动验证。
4. 包装的 DEK 可还原为原始 32 字节；修改密文、nonce 或 tag 会产生密码学错误。
5. 删除包装密钥后，用户事件载荷无法再解密。
6. 序列化的事件 JSON 不包含明文 username、email、nickname 或 bcrypt hash。

运行：

```powershell
dotnet test tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~EncryptionKeyOptionsTests
```

预期：实现密钥解析器前测试失败。

- [ ] **步骤 2：实现选项验证和 envelope 类型**

使用启动时验证的 options。先判断是否为恰好 64 个有效 hex 字符；否则只接受恰好 32 个 UTF-8 字节。分别保存 `AesKey`（归一化后的 32 字节）和 `HmacKey`（原始 UTF-8 字节），不得记录到日志或 API DTO。

**依赖方向（P0-01）：** Domain 定义纯数据值对象，不引用 Infrastructure、Npgsql 或密钥服务。基础设施仓储负责加解密，应用层只通过仓储契约读写。执行 `dotnet list src\AiCs.Domain\AiCs.Domain.csproj reference`，确认没有对上层项目或基础设施项目的引用。

```csharp
public sealed record ProtectedPayload(int Version, string Nonce, string Ciphertext, string Tag);
```

三个二进制字段均用 Base64 表示。AES-GCM 使用新生成的 12 字节 nonce、16 字节 tag，以及 UTF-8 编码的关联数据 `aggregateType:aggregateId:eventType:aggregateVersion`。其中 `aggregateId` 为用户 ID，`aggregateVersion` 为用户版本，不是共享流版本。拒绝不支持的版本和认证失败；不得返回空内容或静默跳过活动用户。

- [ ] **步骤 3：实现每聚合 DEK 包装存储**

`IAggregateDataKeyStore` 暴露以下签名：

```csharp
Task<Result<byte[]>> CreateAsync(string aggregateType, string aggregateId, CancellationToken cancellationToken);
Task<Result<byte[]>> GetAsync(string aggregateType, string aggregateId, CancellationToken cancellationToken);
Task<Result> DestroyAsync(string aggregateType, string aggregateId, NpgsqlTransaction transaction, CancellationToken cancellationToken);
```

使用 `RandomNumberGenerator.GetBytes(32)` 生成 DEK，以根 AES key 通过 AES-GCM 包装，只持久化包装后的 key/nonce/tag/version。`CreateAsync` 返回刚生成的明文 DEK，供事件加密使用；调用方使用后通过 `CryptographicOperations.ZeroMemory` 清零内存。`DestroyAsync` 只删除指定 `(aggregate_type, aggregate_id)` 行，且可幂等重试。

`DestroyAsync` 使用调用方提供的事务和连接，不自行提交。密钥服务只报告密钥缺失，不依赖具体用户事件；是否允许跳过历史载荷由任务 5 的重放逻辑判定。

`IEventPayloadProtector` 暴露 `ProtectedPayload Protect(string aggregateType, string aggregateId, string eventType, long aggregateVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> dataKey)` 和 `Result<byte[]> Unprotect(string aggregateType, string aggregateId, string eventType, long aggregateVersion, ProtectedPayload payload, ReadOnlySpan<byte> dataKey)`。

- [ ] **步骤 4：验证 DEK 擦除**

在 `WrappedDataKeyIntegrationTests` 中加密并持久化一个受保护测试事件，断言销毁 key 前可以解密，销毁后解密失败且只保留密文/envelope 元数据。用户事件流 tombstone 与投影删除场景等用户事件类型在任务 5 建立后再测试。

运行：

```powershell
dotnet test tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~WrappedDataKeyIntegrationTests
```

预期：数据密钥、载荷完整性和擦除断言全部通过。

- [ ] **步骤 5：提交安全基础能力**

```powershell
git add backend-dotnet
git commit -m "feat: add encrypted event payloads and key erasure" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 5：实现用户事件、权限和应用命令

**文件：**
- 新建：`backend-dotnet/src/AiCs.Domain/Users/UserAggregate.cs`
- 新建：`backend-dotnet/src/AiCs.Domain/Users/PermissionSet.cs`
- 新建：`backend-dotnet/src/AiCs.Domain/Users/Events/UserCreatedEvent.cs`
- 新建：`backend-dotnet/src/AiCs.Domain/Users/Events/UserProfileUpdatedEvent.cs`
- 新建：`backend-dotnet/src/AiCs.Domain/Users/Events/UserPasswordChangedEvent.cs`
- 新建：`backend-dotnet/src/AiCs.Domain/Users/Events/UserErasedEvent.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Users/IUserQueries.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Users/IUserEventRepository.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Users/IUserIdGenerator.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Users/IAgentConfigurationOwnershipTransfer.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Users/UserContracts.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Users/UserCommandService.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/UserEventRepository.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/UserProjectionApplier.cs`
- 修改：`backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/UserProjectionRestartTests.cs`
- 新建：`backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlUserQueries.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/UserErasureIntegrationTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/UserCommandServicePostgreSqlTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Domain.Tests/PermissionSetTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Domain.Tests/UserAggregateTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Application.Tests/UserCommandServiceTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Application.Tests/BcryptCompatibilityTests.cs`

**接口：**
- 输入：Compendium `DomainEventBase`、`IEventStore`、任务 3 的顺序消费者和任务 4 的 DEK/载荷保护器。
- 输出：身份事件流、用户投影、`UserSummary`/`AgentProfile` 查询 DTO，以及创建/更新/删除/密码修改应用操作。

- [ ] **步骤 1：先写权限、聚合和 bcrypt 测试**

`PermissionSetTests` 验证以下允许键：`chat`、`kb_test`、`knowledge`、`faqs`、`analytics`、`logs`、`prompts`、`settings`、`users`。规范化须去除首尾空格、重复值，并按 ordinal 排序；未知键应失败；管理员有效权限为全部九项；agent 的空/无效旧权限默认仅有 `chat`。

`UserAggregateTests` 验证：创建用户要求 username/password 和合法 `admin`/`agent` 角色；资料更新只改变传入字段；密码事件只保存 hash；删除事件产生不含 PII 的 tombstone。

`BcryptCompatibilityTests` 验证成本为 `10`、Go 生成的 bcrypt fixture 可以验证、错误密码被拒绝，以及密码超过 72 字节时遵循源运行时行为。

运行：

```powershell
dotnet test tests\AiCs.Domain.Tests\AiCs.Domain.Tests.csproj -c Release --filter "FullyQualifiedName~PermissionSetTests|FullyQualifiedName~UserAggregateTests"
```

预期：领域类型实现前测试失败。

- [ ] **步骤 2：定义加密身份事件载荷**

所有身份事件继承 `DomainEventBase`，显式注册白名单。单站点使用 `AggregateId = "identity"`，`AggregateVersion` 是共享流连续版本；额外的 `long UserId`、`long UserVersion` 标识用户及其连续版本，后者对应 `users.aggregate_version`。每次命令追加一个事件。`UserCreatedEvent` 将用户名、bcrypt 散列、角色、权限、昵称、邮箱等业务字段加密到 `ProtectedPayload`；资料/密码事件只加密变更值。仅重放和投影时解密，不得记录原始密码。

`UserErasedEvent` 除版本、事件 ID、时间戳及内部用户 ID 外不含业务字段，销毁 DEK 后仍可读取。先用真实用户事件扩展任务 3 的消费者：创建要求用户版本为 1；更新和删除必须匹配上一用户版本，影响行数不符就回滚。`UserProjectionRestartTests` 验证追加后宕机、双实例恢复、重复消费、旧更新不能覆盖新密码或复活已删除用户，以及成功创建后立即登录可见。

- [ ] **步骤 3：实现权限规则和用户聚合**

`PermissionSet` 是唯一的权限规范化/验证入口。管理员权限隐式包含全部权限并排序返回。Agent 的空权限默认仅有 `chat`。保留两种创建规则的区别：`CreateAgent` 缺少 role 时默认为 `agent`；管理员 `CreateUser` 必须显式提供 `admin` 或 `agent`。

PostgreSQL ID generator 从 `user_id_seq` 取得正的 `bigint`；公开 ID 以 JSON 数字序列化，与 Go `uint` 的 JSON 形状一致。

- [ ] **步骤 4：实现命令与查询服务**

`IUserEventRepository` 使用 Compendium `Result<T>`、预期事件流版本实现加载/追加。`UserCommandService` 使用 `BCrypt.Net.BCrypt.HashPassword(password, workFactor: 10)` 和 `BCrypt.Net.BCrypt.Verify`。用户名不存在与密码错误必须返回相同的无效凭据结果。

`UserContracts.cs` 定义以下 DTO，控制器不得收到密码 hash：

```csharp
public sealed record UserSummary(
    long Id, string Username, string Role, IReadOnlyList<string> Permissions,
    string AvatarUrl, string Nickname, string Email, bool ReceiveAiConversations,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record AgentProfile(
    long Id, string Username, string Role, IReadOnlyList<string> Permissions,
    string AvatarUrl, string Nickname, string Email, bool ReceiveAiConversations);

public sealed record AuthenticatedUser(long Id, string Username, string Role);
public sealed record UserCredential(
    long Id, string Username, string Role, string PasswordHash,
    IReadOnlyList<string> Permissions);
```

`UserCredential` 只能由应用层认证服务消费，不得由控制器返回。`IUserIdGenerator.NextAsync(ct)` 返回 `Task<Result<long>>`。`IUserQueries` 提供 `ListAsync(ct)`、`GetByIdAsync(id, ct)`、`GetProfileAsync(id, ct)`、`FindCredentialsByUsernameAsync(username, ct)` 和 `FindAuthenticatedUserByIdAsync(id, ct)`，分别返回对应 DTO 的 `Task<Result<T>>`；未找到时返回明确错误结果。`IUserEventRepository` 提供 `LoadAsync(id, ct)` 和带 `expectedVersion` 参数的 `AppendAsync(aggregate, expectedVersion, ct)`。所有方法都接受 `CancellationToken`。

用户管理规则：

- `CreateUser`：username/password 必填；role 只能是 `admin` 或 `agent`；agent 空权限默认 `chat`；新用户 `receive_ai_conversations=true`；可选 nickname/email 去首尾空格；重复用户名映射 Go 错误。
- `UpdateUser`：只修改请求中提供的字段；role 变更必须验证；管理员权限隐式全开/不存；agent 空权限恢复为 `chat`；空 patch 返回当前 summary。
- `DeleteUser`：拒绝删除调用者本人和任何管理员。删除前通过 `IAgentConfigurationOwnershipTransfer` 取得转移数量；本阶段全新库没有 AI 配置，数量为 `0`。接入配置后，必须先实现可重试的归属转移并验证非零数量，再开放该功能。用户删除按步骤 6 执行。
- `UpdatePassword`：禁止修改管理员目标账号密码；新密码必填；本人修改必须提供并验证 `old_password`；管理员修改其他 agent 密码不要求旧密码。
- `GetProfile`/`UpdateProfile`：仅读取/更新 nickname、email、`receive_ai_conversations`；此服务不接受头像更新。

- [ ] **步骤 5：在追加前协调用户名唯一性（P0-02）**

所有身份写入口（含 `CreateUser`、`CreateAgent`、默认管理员初始化）遵循同一协议。共享流只串行化身份变更，不包含聊天等高频事件。先用发布版适配器验证两个独立连接对同一预期版本并发追加恰有一个成功；若无法保证，停止实施，不依赖投影唯一约束补救。

1. 读取身份流头版本 `h`，等待持久游标追至 `h`。在同一个 PostgreSQL 可重复读快照内确认游标仍等于 `h`，再按 `app_username_ci` 查询用户名、校验权限和目标用户版本。游标已前进就重新读取。发现重名直接返回 `400 {"error":"用户名已存在"}`，不生成事件或密钥。
2. 退出快照事务，创建时分配新 ID 和专属 DEK。以 `expectedVersion=h` 追加版本 `h+1` 的事件。并发冲突时重新取得流头、等待投影并重新校验，不能只更新预期版本重发旧决定。不同用户名冲突可有限重试；重试耗尽报告失败。
3. 确认追加成功后等待投影提交才返回成功。结果未知时按原事件 ID、流位置核对，禁止盲目重发或删密钥。仅在确认该位置已由其他事件占用且候选用户从未提交时，才清理未使用的候选密钥。已提交事件触发投影唯一约束是完整性故障，须停止推进、保留 DEK 并报警。

`UserCommandServicePostgreSqlTests` 让两个实例在相同 `h` 上并发创建同名、大小写或重音等价用户名，覆盖投影滞后和追加回执丢失。断言只提交一个创建事件、一条可见用户记录、一份有效 DEK；从零重建结果一致。不同用户名均可成功，删除完成后重用名称必须分配新 ID 和新 DEK。

- [ ] **步骤 6：让擦除可重试、可恢复（P0-04）**

删除命令只追加 `UserErasedEvent`，它就是持久擦除请求。顺序消费者在同一 PostgreSQL 事务内删除对应用户投影、调用 `DestroyAsync` 删除包装 DEK、写事件收据并推进游标。任一步失败全部回滚，记录事件 ID 和版本，重启后从原游标重试；仅在事务提交后确认删除成功。不得缓存解包后的密钥。启动时先追平身份流再开放业务请求；登录、权限和资料读取先等待请求开始时的流头，未追平不得使用旧投影放行。

重建前暂停身份写入并追平待擦除事件，在固定流头下先收集已擦除用户 ID 与删除版本，随后从零重建投影、收据及游标。只跳过有对应删除事件的该用户早期载荷，仍按顺序记录消费进度；重建时该删除事件允许投影和 DEK 已不存在。其他缺钥、认证失败、删除后同 ID 再写均停止重放。不得重置密钥表或 ID 序列。

`UserErasureIntegrationTests` 分别在删除事件提交后、删除投影后、销毁 DEK 后、写收据后及事务提交但响应前终止进程。重启并重复投递，断言游标不越过未完成删除、用户及 DEK 最终均不存在、重建无法恢复敏感值、其他用户仍可登录。另测无删除事件的缺钥必须报错。

- [ ] **步骤 7：运行定向测试并提交身份领域**

运行：

```powershell
dotnet test tests\AiCs.Domain.Tests\AiCs.Domain.Tests.csproj -c Release
dotnet test tests\AiCs.Application.Tests\AiCs.Application.Tests.csproj -c Release
dotnet test tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~UserCommandServicePostgreSqlTests|FullyQualifiedName~UserErasureIntegrationTests|FullyQualifiedName~UserProjectionRestartTests"
```

预期：领域/应用测试全部通过；PostgreSQL 集成测试覆盖并发、重复用户名、预期版本、投影可见性和擦除。

```powershell
git add backend-dotnet
git commit -m "feat: add event-sourced user and permission domain" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 6：实现与 Go 兼容的 Agent token 和认证

**文件：**
- 新建：`backend-dotnet/src/AiCs.Application/Authentication/AgentTokenService.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Authentication/AgentTokenAuthenticationHandler.cs`
- 新建：`backend-dotnet/tests/AiCs.Application.Tests/AgentTokenServiceTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Api.ContractTests/AgentTokenAuthenticationHandlerTests.cs`

**接口：**
- 输入：`TimeProvider`、原始 `ENCRYPTION_KEY` UTF-8 字节和请求头、查询参数。不依赖用户查询或控制器。
- 输出：`Generate(long userId, TimeSpan? lifetime = null)` 返回 `AgentToken(string Token, long ExpiresAt)`；`bool TryValidate(string token, out long userId)`；认证方案只产生用户 ID 声明。

- [ ] **步骤 1：先写确定性的 Go token 兼容测试**

使用固定 `TimeProvider` 和固定密钥，验证 token 完全遵循 Go 格式：

```text
base64url-no-padding(UTF8("<userId>:<unix-expiry>"))
.
base64url-no-padding(HMAC-SHA256(raw-UTF8-secret, UTF8(payload-encoded)))
```

验证 Go 生成的 fixture 可解析；篡改 payload/signature、无效 base64、零或非数字 user ID、无效 expiry、过期 token 均失败。严格匹配 Go 过期规则：当 `now.ToUnixTimeSeconds() == expiry` 时仍有效；只有 `nowUnix > expiry` 才失效。默认时长为 24 小时；传入非正时长时回退到 24 小时。

运行：

```powershell
dotnet test tests\AiCs.Application.Tests\AiCs.Application.Tests.csproj -c Release --filter FullyQualifiedName~AgentTokenServiceTests
```

预期：token service 实现前测试失败。

- [ ] **步骤 2：实现 token 生成和解析**

对编码后的 payload 文本签名，不对解码后的 payload bytes 签名。使用原始环境变量 UTF-8 bytes 作为 `HMACSHA256` 密钥；通过 `CryptographicOperations.FixedTimeEquals` 比较签名；使用无 padding 的 Base64URL。token 中不得包含 role 或 permissions。

- [ ] **步骤 3：接入 ASP.NET 认证**

认证 handler 按以下顺序提取 token：不区分大小写的 `Bearer ` Authorization 值（去除首尾空格）；其次非空 `X-Agent-Token`；最后查询参数 `ws_token`。有效格式的非空 Bearer token 一旦存在，即使内容无效也不得回退使用其他 header。空 Bearer 值在 trim 后按 Go 逻辑继续检查后续来源。绝不信任 `X-User-Id`。

**认证与授权分离（P1-02）：** 按 `backend/middleware/agent_auth.go` 校验签名、用户 ID 和有效期，通过后只设置 `NameIdentifier`。认证处理器不查库，不签发角色声明。受保护路由认证失败返回 401 `{"error":"未授权访问，请登录"}`，不重定向。令牌有效不代表账户存在或有权限，任务 7 在端点按 Go 的顺序处理。

- [ ] **步骤 4：验证认证来源优先级和篡改拒绝**

`AgentTokenAuthenticationHandlerTests` 通过 `DefaultHttpContext` 和认证服务直接调用处理器，不使用尚未创建的 HTTP 路由。覆盖三个来源、Bearer 大小写与优先级、无效/过期令牌、忽略 `X-User-Id`、有效令牌只有 ID 声明。端点级鉴权测试移至任务 7（P1-04）。

运行：

```powershell
dotnet test tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~AgentTokenAuthenticationHandlerTests
```

预期：不注册数据库或用户查询服务也能运行全部处理器测试。

- [ ] **步骤 5：提交 token 认证**

```powershell
git add backend-dotnet
git commit -m "feat: add compatible agent token authentication" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 7：添加身份控制器、健康检查和默认管理员初始化

**文件：**
- 新建：`backend-dotnet/src/AiCs.Api/Controllers/AuthController.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Controllers/AdminUsersController.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Controllers/ProfileController.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Controllers/HealthController.cs`
- 新建：`backend-dotnet/src/AiCs.Application/Health/IRetrievalHealth.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Authorization/AdminAccessFilter.cs`
- 新建：`backend-dotnet/tests/AiCs.Api.ContractTests/AgentAuthenticationContractTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Api.ContractTests/RetrievalHealthContractTests.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Serialization/GoTimestampJsonConverter.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Configuration/BootstrapAdminOptions.cs`
- 新建：`backend-dotnet/src/AiCs.Api/Configuration/DefaultAdminBootstrapper.cs`
- 修改：`backend-dotnet/src/AiCs.Api/Program.cs`
- 新建：`backend-dotnet/tests/AiCs.Api.ContractTests/IdentityControllerContractTests.cs`
- 新建：`backend-dotnet/tests/AiCs.Api.ContractTests/BootstrapAdminTests.cs`

**接口：**
- 输入：任务 5 的应用命令/查询和任务 6 的令牌认证。
- 输出：根路径和 `/api` 双路由，遵守 Go JSON、状态码和错误契约。

- [ ] **步骤 1：先写控制器契约测试**

控制器实现前添加测试：

1. `POST /login` 和 `/api/login`：字段缺失 → 400 `{"error":"用户名和密码不能为空"}`；凭据错误 → 401 `{"error":"用户名或密码错误"}`；成功 → 200，含 `message`、`user_id`、`username`、`role`、`ws_token`、`ws_token_exp`、`permissions`。
2. `POST /logout` 和 `/api/logout`：返回 200 `{"message":"退出成功"}`，不撤销 token。
3. 管理员用户 list/get/create/update/delete/password 路由要求已认证管理员；非管理员收到 403 `{"error":"权限不足，只有管理员才能执行此操作"}`。
4. Profile GET/PUT 只允许认证用户访问自己的 `user_id`；访问其他 ID 返回 403 `{"error":"无权访问其他用户的资料"}`。
5. 根路径和 `/api` 路由返回相同字段名和值。
6. User summary 含 `id`、`username`、`role`、`permissions`、`nickname`、`email`、`avatar_url`、`receive_ai_conversations`、`created_at`、`updated_at`；profile DTO 含 `id`、`username`、`role`、`permissions`、`avatar_url`、`nickname`、`email`、`receive_ai_conversations`。
7. `RetrievalHealthContractTests` 分别模拟 Embedding 成功、失败、向量禁用、向量检索失败、空指标和非空指标。数据库可用但 Embedding 失败必须返回 503；数据库就绪状态单独测试。
8. `AgentAuthenticationContractTests` 在两套路由重放任务 6 的来源优先级用例。创建客服并登录，管理员删除该客服后，用原有效令牌分别访问管理端和本人资料，断言下表的不同错误，不允许统一返回认证失败。

运行：

```powershell
dotnet test tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~IdentityControllerContractTests
```

预期：端点尚未映射时测试失败。

- [ ] **步骤 2：实现双路由和控制器响应**

例如使用以下路由方式：

```csharp
[ApiController]
[Route("")]
[Route("api")]
public sealed class AuthController : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("login")]
    public Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken);

    [AllowAnonymous]
    [HttpPost("logout")]
    public IActionResult Logout();
}
```

Admin、Profile 和 Health 控制器使用相同的双路由属性。设置 `JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower`。管理员创建和更新返回 `message`（创建成功或更新成功）和 `user`；删除返回 `message` 和 `transferred_ai_configs`；创建客服返回 `message`、`user_id`、`username`、`role`；改密返回 `{"message":"密码更新成功"}`。

**按端点映射错误（P1-05）：** 对照 `backend/controller/admin_controller.go`、`profile_controller.go` 和 `helper.go`。下表错误均为单字段 JSON `{"error":"错误文案"}`。认证先于授权；管理接口由 `AdminAccessFilter` 读取当前调用者并校验角色，再解析目标 ID 和正文。本人资料先解析路径，再比较令牌 ID，PUT 在检查本人后才绑定正文。不得让 `[ApiController]` 默认的 `ValidationProblemDetails`、路由数字约束或默认 403 空响应抢先返回。对需要控制顺序的操作，在上述检查完成后显式读取并解析 JSON。

| 场景（按检查顺序） | HTTP | 错误文案 |
|---|---:|---|
| 受保护接口无有效令牌 | 401 | 未授权访问，请登录 |
| 管理接口令牌有效，调用者不存在 | 401 | 用户不存在 |
| 调用者存在但非管理员，即使具有 `users` 权限 | 403 | 权限不足，只有管理员才能执行此操作 |
| 管理目标 ID 解析失败或为 0 | 400 | 用户ID不合法 |
| 管理员查询、更新、删除或改密的目标不存在 | 404 | 用户不存在 |
| 资料路径 `user_id` 无法按十进制无符号整数解析 | 400 | user_id 不合法 |
| 资料 ID 解析成功但与调用者不同（含 0） | 403 | 无权访问其他用户的资料 |
| 本人资料 GET 或有效 PUT 查不到用户 | 500 | 用户不存在 |
| 登录正文解析失败或必填字段为空 | 400 | 用户名和密码不能为空 |
| 用户创建、更新、改密或资料 PUT 正文解析失败 | 400 | 请求参数错误 |

`POST /admin/agents` 的解析错误按 Go 录制文案单独映射，不返回 .NET 异常文本。补测“非管理员 + 非法 ID + 畸形正文”和“跨用户资料 + 畸形正文”，确认拒绝顺序。未预期故障记录脱敏诊断并按操作返回 500，不得伪装成成功。

注册 `GoTimestampJsonConverter` 处理 `DateTimeOffset` 和 `DateTime`；用采集的 Go JSON fixture 校验 `created_at`/`updated_at` 的 UTC offset 和小数秒格式。输出尽可能短的 RFC3339 小数秒表示，且不得丢失 PostgreSQL 微秒精度。

本计划不实现 `/agent/avatar/{user_id}`，该功能依赖后续 Supabase Storage 计划。不得添加空壳 WebSocket 或聊天端点。

- [ ] **步骤 3：实现健康检查和默认管理员初始化**

**业务健康与运行状态分离（P1-01）：** Host 存活只检查进程响应；内部就绪检查验证 PostgreSQL、迁移和身份投影恢复状态，不占用公开业务路由。对照 `backend/main.go` 的实际注册、`backend/controller/health_controller.go` 和 `backend/service/rag/{health,metrics,retrieval}.go`：

- `IRetrievalHealth` 提供 `Task<Result> CheckAsync(CancellationToken ct)` 和 `IReadOnlyDictionary<string, double> GetMetrics()`。根路径和 `/api` 的 `GET /health` 使用该检查：获取 Embedding 服务并嵌入 `"health check"`；仅当向量服务可用时，以对应维度、各元素为 `0.1` 的向量检索前 1 条，不设过滤条件。成功返回 200 `{"status":"healthy","error":""}`，任一步失败返回 503，`status` 为 `unhealthy`，`error` 按 Go 对应失败样例比较。
- 两套 `GET /health/metrics` 返回 200 和真实检索统计对象：`total_queries`、`successful_queries`、`failed_queries`、`success_rate`、`cache_hits`、`cache_misses`、`cache_hit_rate`、`average_latency_ms`、`min_latency_ms`、`max_latency_ms`。按 Go 校验百分比、零分母和整数毫秒。未初始化提示只对应控制器未注入服务的分支，不能用作正常启动基线。
- 本阶段仅测试宿主注入可控实现，并用与 Go 一致的成功、失败和指标样例验证响应。普通 Host 未接入真实检索服务时不映射这四条业务路由，不返回虚构健康或指标。RAG 计划必须接入真实 MEAI 和向量适配器，再完成四条路由的运行时差分；此前不得切换部署。

服务启动前必须验证 `ENCRYPTION_KEY`。`ADMIN_USERNAME` 默认 `admin`；没有 `ADMIN_PASSWORD` 时记录警告并跳过创建。有密码时仅当用户名不存在才创建默认管理员；不得重置既有管理员密码。使用 bcrypt 成本 `10` 和 admin role。不得记录 `ADMIN_PASSWORD`、加密材料或 token 签名。

- [ ] **步骤 4：验证 HTTP 契约和管理员初始化**

运行：

```powershell
dotnet test tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter "FullyQualifiedName~IdentityControllerContractTests|FullyQualifiedName~BootstrapAdminTests|FullyQualifiedName~AgentAuthenticationContractTests|FullyQualifiedName~RetrievalHealthContractTests"
```

预期：所有契约测试在 Testcontainers PostgreSQL 上通过；覆盖双路由、管理员/非管理员权限、本人资料限制、无密码时跳过创建、初始化幂等及所有响应字段名。

- [ ] **步骤 5：提交身份 API**

```powershell
git add backend-dotnet
git commit -m "feat: expose identity and health endpoints" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## 任务 8：Release 验证、本地运行文档和交接

**文件：**
- 新建：`backend-dotnet/README.md`
- 修改：`porting/03-acceptance.md`
- 修改：`porting/Invoke-IdentityDiff.ps1`、`porting/test_identity_diff.py`
- 修改：`backend-dotnet/src/AiCs.Api/Serialization/GoTimestampJsonConverter.cs`、`backend-dotnet/src/AiCs.Api/Authentication/AgentTokenAuthenticationHandler.cs` 及对应 API contract tests（由差分验证发现的线路差异）
- 新建：`backend-dotnet/tests/AiCs.Api.DifferentialTestHost/`，并加入 `backend-dotnet/AiCs.slnx`
- 仅当 renderer 输出改变时修改：`porting/02-differences.md`

**接口：**
- 输入：已完成任务 1-7。
- 输出：可复现的本地运行/测试说明，以及本切片的量化验收记录。

- [x] **步骤 1：编写本地配置说明**

`backend-dotnet/README.md` 必须说明 SDK `10.0.100`/`latestFeature`、公开 NuGet restore、`ENCRYPTION_KEY` 格式、可选 `ADMIN_USERNAME`/`ADMIN_PASSWORD`、必需的 `ConnectionStrings__Postgres`、migration 行为、测试前置条件（Testcontainers 需要 Docker）、命令及本阶段实现的路由。明确说明头像、WebSocket、聊天、AI/MEAI、Supabase Storage 和 Pgvector 不在本计划范围内。

- [x] **步骤 2：运行最终验证并记录结果**

在 `E:\GitHub\AI-CS\backend-dotnet` 运行：

```powershell
dotnet restore AiCs.slnx --configfile NuGet.Config
dotnet build AiCs.slnx -c Release --no-restore
dotnet test AiCs.slnx -c Release --no-build
```

预期：构建零警告/错误；每个测试项目都有非零测试数；不得因缺少 PostgreSQL/Docker 而静默跳过测试。再从 `E:\GitHub\AI-CS\backend` 运行 `go test ./...`；任务 1 已确认当前 Go backend 文件与固定参照一致。

- [x] **步骤 3：对 .NET 重放 Go 语料（P1-03）**

从仓库根目录运行，18081 为全新 .NET 身份实例，18082 为注入可控检索实现的测试宿主。脚本的 `-Suite` 按语料目录选择用例，不得把未选范围计入通过数。

```powershell
.\porting\Invoke-IdentityDiff.ps1 -Mode Verify -BaseUri http://127.0.0.1:18081 -Suite auth,users,profile
```

`-Suite` 只筛选执行和比较的组；请求前仍必须校验全部固定引用、标准语料、期望文件和完整路由清单。`Record` 不接受 `-Suite`，省略 `-Suite` 时 `Verify` 仍执行全语料。

健康语料由 gated Python 集成测试启动并停止 `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/`，再通过外部 PowerShell runner 访问仅绑定 `http://127.0.0.1:18082` 的 Kestrel fake。它不连接 PostgreSQL、真实 AI 或向量服务：

```powershell
$env:AICS_HEALTH_HOST_INTEGRATION = '1'
python -B -m unittest -v porting.test_identity_diff.DifferentialHealthHostTests
Remove-Item Env:\AICS_HEALTH_HOST_INTEGRATION
```

验收分别记录：身份 **112 个场景 / 22 个方法/路径组合**、健康 **6 个场景 / 4 个方法/路径组合**，均要求用例非零、无缺失、未批准差异为零。真实健康及指标 4 条另列为未验收，不能合并成 26 条真实路由已通过。RAG 接入后对普通 Host 不带 `-Suite` 重放全部语料。

- [x] **步骤 4：记录量化结果**

在 `porting/03-acceptance.md` 记录 SDK 版本、Release 构建警告/错误数、各项目测试总数/通过/失败/跳过数、PostgreSQL 集成状态、Go 基线结果、已实现路由和未解决依赖（头像/Storage、AI 配置转移实现、WebSocket/聊天、其他后端域）。C01/C02/C03 在本身份切片中只能标为部分覆盖，不得用身份测试声称整个后端范围已完成。

- [x] **步骤 5：提交并停止在本计划边界**

```powershell
git add backend-dotnet porting
git commit -m "docs: record .NET identity slice acceptance" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

本任务结束时不得开始下一个子系统计划。下一份独立计划应覆盖聊天/会话/消息事件及 HTTP/WebSocket 兼容；AI/MEAI、文档/RAG、存储和运营能力分别放在后续计划中。

## 自审清单

- **规格覆盖：** Host 和数据库初始化（任务 2-3）；Compendium 事件追加、事件类型白名单、预期版本并发、持久投影与恢复（任务 3）；C01/C02 加密与擦除（任务 4）；用户/权限行为（任务 5）；token 兼容与鉴权提取（任务 6）；根路径及 `/api` 契约、健康检查、管理员初始化（任务 7）；Release 量化结果和剩余风险（任务 8）。
- **明确排除：** 本计划不声称完成 WebSocket/聊天、头像文件传输、AI/MEAI、Supabase Storage、Pgvector、知识库/RAG、分析、日志、SMTP、Redis 或部署切换。
- **类型一致性：** `long` 用户 ID 对应 PostgreSQL `bigint` 和 Go JSON 整数；事件流 ID 为 `string`；共享流版本、用户版本和投影游标均为 `long`，不混用；DEK/AES key 为 32 字节；令牌过期时间为 Unix 秒（`long`）。
- **占位检查：** 每项任务都列出文件、接口、行为、命令和预期结果，不留未完成步骤。
- **已知实施门槛：** Compendium PostgreSQL adapter 是独立发布包，与本地 Compendium source checkout 不同。依赖其 API 或启用 Host 前，先验证 .NET 10 实际还原和无请求 tenant 的事件存储集成测试。
