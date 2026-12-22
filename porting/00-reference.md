# 参照锁

| 用途 | 仓库 | 固定版本 |
|---|---|---|
| Go 可观察行为 | `geffzhang/AI-CS` | `19b298db1d7e47f5532ddcea6051c2e9e3f2988d` |
| Compendium 设计/API | `E:\GitHub\Compendium` | `c638eb2f2872335f4effcad4d7baabe2d81a1996` |
| Go `backend` 树 | AI-CS | `24b57d5c8208051321f30f5e186e53d25033b022` |

规格：[`docs/superpowers/specs/2026-12-22-ai-cs-dotnet10-port-design.md`](../docs/superpowers/specs/2026-12-22-ai-cs-dotnet10-port-design.md)。脚本检查 [`reference-lock.json`](reference-lock.json) 的两个 commit 对象、Go 树指纹、暂存区、工作树和未跟踪的 Go 源文件（含被忽略的文件）。`Record` 只从固定 Go commit 的 `git archive` 构建，并由内部进程监督器检查实际监听 PID、专用 MySQL 容器和 Embedding 假服务；不能录制调用者提供的地址或语料目录。锁不追踪当前分支；增删用例须显式修改独立的 `identityCases` 清单并审核。

目标 `net10.0`；SDK `10.0.100`，`rollForward: latestFeature`。仅依赖发布的 NuGet 包，不引用该 Compendium checkout，不假设 `1.0.5-preview.8` 和 checkout 等同。当前阶段使用 `Compendium.Adapters.PostgreSQL` `1.0.2`；后续保留 `Compendium.Adapters.Supabase` `1.1.0-preview.4`、`Compendium.Adapters.Pgvector` `1.0.0-preview.0`、`Microsoft.Extensions.AI` `11.1.0`。本任务不实现应用代码、不改 Go 或前端。

## 公开的合成互操作向量

这些值只用于离线测试，未部署到任何实例。Go 标准库生成 HMAC 向量，锁定 Go 的 `ParseAgentToken` 接受该向量；bcrypt 由 Go `GenerateFromPassword` 生成并经 `CompareHashAndPassword` 验证成本与口令。

| 字段 | 合成值 |
|---|---|
| HMAC 原始 UTF-8 输入（不要 hex 解码） | `0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef` |
| HMAC 用户 ID / 固定签发时刻 / 到期 Unix 秒 | `42` / `4102358400` / `4102444800` |
| HMAC 无填充 base64url 令牌 | `NDI6NDEwMjQ0NDgwMA.WlgAJT5MJt-T09AGa24cehMLydSgehOBbMNOTYKNPGE` |
| bcrypt 公开测试口令 / 成本 | `public-bcrypt-fixture` / `10` |
| Go bcrypt 散列 | `$2a$10$G1ABe0jXSr.PPfU0xkzzcuI1mrQ4SuucfwBt9jLal3cvctpeJwzQO` |
