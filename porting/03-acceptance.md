# 身份基线验收（任务 1）

固定 Go `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`，Compendium `c638eb2f2872335f4effcad4d7baabe2d81a1996`。此账只验收 Go 参照及差分器；.NET Host、Release 零警告零错误、非零 .NET 测试、PostgreSQL 和前端联调属于后续任务。

## 重现

在仓库根执行，要求 PowerShell 7.5+、Git、可访问两个锁定对象的本地仓库。Compendium checkout 路径非同级时使用 `-CompendiumPath`。

```powershell
git cat-file -e '19b298db1d7e47f5532ddcea6051c2e9e3f2988d^{commit}'
git -C E:\GitHub\Compendium cat-file -e 'c638eb2f2872335f4effcad4d7baabe2d81a1996^{commit}'
git diff --quiet 19b298db1d7e47f5532ddcea6051c2e9e3f2988d -- backend
New-Item -ItemType Directory -Force .identity-local\run | Out-Null
Push-Location backend
go test -count=1 -json ./...
# 从锁定且未改动的 backend 构建 Go 应用。
go build -o ..\.identity-local\run\reference.exe .
Pop-Location
```

每次调用前**新建实例**，不要复用 Verify/Record 后的数据库或真实服务。脚本本身不负责创建、重置或销毁实例；调用方负责以下夹具：

1. MySQL `8.4.7`，空库以 `utf8mb4_unicode_ci` 创建（服务端 `--character-set-server=utf8mb4 --collation-server=utf8mb4_unicode_ci --default-time-zone=+08:00`）。使用唯一容器名和 `127.0.0.1` 端口发布，运行完删除自有容器及其匿名数据卷。后续 .NET 使用空 PostgreSQL，不连接此 MySQL。
2. 在仓库内临时工作目录（如 `.identity-local\run`）运行构建结果，确保该目录和上级目录无 `.env`；为子进程构造允许列表环境，不继承服务配置。`SERVER_HOST=127.0.0.1`，`SERVER_PORT=18080`，`DB_*` 指向上述空库，`ADMIN_USERNAME=identity-fixture-admin`。Go 进程的本地时区必须是 `+08:00`（Linux 可用 `TZ=Asia/Shanghai`，Windows 使用本地时区，不为测试改系统时区）。设置 `MILVUS_DISABLED=true`、`IP2REGION_DISABLED=true`、`SYSTEM_LOG_MIN_LEVEL=none`，不配置 Redis、外部搜索等服务。丢弃 Go 进程 stdout/stderr 或在内存消费；默认 Gin 日志可能含 `ws_token` 查询参数，不能持久化。等 TCP 就绪，**不要**用 `/health` 探活。
3. OpenAI-compatible Embedding 假服务只监听 loopback，`EMBEDDING_TYPE=openai`、`EMBEDDING_API_URL` 指向该服务、`EMBEDDING_API_KEY` 为随机测试值。验证请求 `POST /embeddings`、`input` 为 `["health check"]`。每轮新假服务按顺序答复 200、503、200、503；200 返回 `{"data":[{"embedding":[…]}]}`（1536 个 `0.1`），503 返回紧凑 JSON `{"error":"fixture unavailable"}`。不访问外部模型。
4. 将相同的随机 `ADMIN_PASSWORD` 和 `ENCRYPTION_KEY` 注入临时 Go 子进程和运行差分的 PowerShell 进程。差分器另需 `IDENTITY_DIFF_AGENT_PASSWORD`、`IDENTITY_DIFF_NEW_PASSWORD`、`IDENTITY_DIFF_WRONG_PASSWORD`（与管理员测试口令均应互异、12–72 个安全 ASCII 字符），并显式设置 `IDENTITY_DIFF_DISPOSABLE=1`。不要持久化这些值，测试完成即销毁进程和库。

```powershell
.\porting\Invoke-IdentityDiff.ps1 -Mode Record -BaseUri http://127.0.0.1:18080
# 丢弃实例和假服务状态后重新创建，再运行：
.\porting\Invoke-IdentityDiff.ps1 -Mode Verify -BaseUri http://127.0.0.1:18080
```

只有 `Record` 写期望文件；只从锁定 Go 二进制录制，不从 .NET 重录。`Verify` 按用例、方法、实际请求路径（独立校验并绑定动态 ID）、状态、内容类型和 JSON 递归比较。对象不要求键顺序，数组要求顺序；缺失、空字符串、`null`、数字和字符串不同。ID、时间与令牌只在验证线路值后使用稳定占位符；状态和响应中其它固定数值保留原类型。

## 结果

| 门槛 | 结果 |
|---|---|
| 固定对象、Go 树指纹与干净 Go 工作树 | 通过 |
| Go 编译与 `go test -count=1 -json ./...` | 编译通过；2 通过、0 失败、0 跳过 |
| Go `Record` / 新实例 `Verify` | 110 个用例、26 个方法/路径组合，差异 0 |
| 四个独立副本的 `Verify -CorpusPath <副本>` | 改状态码、删除字段、数字变字符串、删除期望用例：均退出 1，原始期望文件不变 |
| 脚本故障路径 | 空语料、期望用例未执行、网络失败、非 loopback 地址均非零退出 |
| 默认管理员启动检查 | 未设置口令 401；设置口令重启 200；更换启动口令再重启：原口令 200、新口令 401 |

指标未初始化单独用 Go `httptest` 观察，不在正常性 HTTP 语料中。仅覆盖身份范围；不声称完成数据库历史迁移、.NET 行为等价或 WebSocket 验收。
