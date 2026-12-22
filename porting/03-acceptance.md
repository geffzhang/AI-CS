# 身份基线验收（任务 1）

固定 Go `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`，Compendium `c638eb2f2872335f4effcad4d7baabe2d81a1996`。此账只验收 Go 参照及差分器；.NET Host、Release 零警告零错误、非零 .NET 测试、PostgreSQL 和前端联调属于后续任务。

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
