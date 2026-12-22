# 身份行为基线

`backend/router/router.go` 对下列每项注册根路径和 `/api` 前缀两份。语料通过真实 Go HTTP 服务执行；两轮各重新创建独立客服记录（不复用 ID），并在下一前缀开始前验证实例只剩引导管理员。

| 方法 | 根路径（另有 `/api`） | 状态与线路行为 |
|---|---|---|
| GET | `/health` | 200 `{"status":"healthy","error":""}`；依赖失败 503 `{"status":"unhealthy","error":"…"}` |
| GET | `/health/metrics` | 200 检索指标对象；服务未初始化则 200 `{"message":"性能指标服务未初始化"}` |
| POST | `/login` | 缺失、空值或类型非法 400 `用户名和密码不能为空`；错误账号或口令 401 `用户名或密码错误`；成功返回身份、权限和签名令牌 |
| POST | `/logout` | 公开，200 `退出成功`，不撤销 token |
| GET | `/admin/users` | 按 `created_at DESC` 返回用户摘要数组 |
| GET | `/admin/users/{id}` | 200 用户摘要；非法 ID 400，不存在 404 |
| POST | `/admin/users` | 200 `{message,user}`；必填用户名、口令与 `admin`/`agent` 角色，重复名称或无效权限 400 |
| PUT | `/admin/users/{id}` | 200 `{message,user}`；可改角色、权限、昵称、邮箱和 `receive_ai_conversations` |
| DELETE | `/admin/users/{id}` | 200 `{message,transferred_ai_configs}`；不存在 404，当前用户和管理员不能通过此接口删除 |
| PUT | `/admin/users/{id}/password` | 200 `密码更新成功`；管理员口令只由环境/数据库维护，目标是其他用户时管理员可省略旧口令，提供错误旧口令也不阻止管理员重置。两种重置分别注入不同新口令，紧接验证新口令登录成功、旧口令失败 |
| POST | `/admin/agents` | 200 `{message,user_id,username,role}`；空角色默认 `agent`；请求 `permissions` 不传给旧创建服务 |
| GET | `/agent/profile/{user_id}` | 200 资料对象；非本人 403，非法 ID 400，已删除账号的有效旧 token 请求本人资料返回 500 `用户不存在` |
| PUT | `/agent/profile/{user_id}` | 200 更新后资料对象；与 GET 同样的本人限制，错误参数 400 |

## 规则及依据

- **认证**：`backend/controller/auth_controller.go`、`backend/service/auth_service.go`、`backend/middleware/agent_auth.go`、`backend/utils/ws_token.go`。登录返回 `message,user_id,username,role,permissions,ws_token,ws_token_exp`；ID 与到期是数字。HTTP 优先使用 Bearer，然后 `X-Agent-Token`，最后 query `ws_token`，不会用 `X-User-Id` 确定身份。管理员路由回查身份：无有效 token 401，普通客服 403。资料要求路由 ID 等于经过认证的 ID，管理员也不能代读。
- **账号与权限**：`backend/controller/admin_controller.go`、`backend/service/user_service.go`、`backend/service/permissions.go`、`backend/repository/user_repository.go`。MySQL 测试库 `utf8mb4_unicode_ci`：大小写和 `é`/`e` 等价，保留原始拼写；查询、重复用户名检查和唯一索引同用该排序规则。普通客服默认 `["chat"]`，管理员权限为排序后的全部权限；显式数组去重排序，未知键拒绝。默认接收 AI 对话。无 HTTP 自助改管理员密码；非管理员需校验旧密码是服务规则，但此管理员路由不会到达那一分支。
- **资料**：`backend/controller/profile_controller.go`、`backend/service/profile_service.go`。资料保留 `id`、`username`、`role`、`permissions`、`avatar_url`、`nickname`、`email`、`receive_ai_conversations`，没有密码或时间戳；空字符串不同于 `null` 或字段不存在。
- **时间**：用户摘要额外携带 `created_at`、`updated_at`。本夹具的 HTTP Go JSON 使用 RFC3339 `+08:00`，至多毫秒精度，无末尾小数零。创建、读取和修改均检查时间形状与相对关系；不可把具体日期写入 corpus。`created_at` 不变，`updated_at` 不倒退、不随读取改变，已检查的修改响应或后续查询应落在对应写请求期间。
- **启动**：`backend/main.go` 的 `initDefaultAdmin` 在迁移后运行，缺省用户名 `admin`，没有 `ADMIN_PASSWORD` 则跳过；已有同名记录不覆盖密码或角色；创建时角色为 `admin`、bcrypt 成本为 10。HTTP 语料验证在空库自动创建的临时管理员可登录并拥有完整权限。另在独立空库启动验证：不设口令时默认用户名登录 401；设置临时口令重启后 `admin` 登录 200；再用不同口令重启不会改写旧口令（新口令 401、原口令 200）。
- **健康**：`backend/controller/health_controller.go`、`backend/service/rag/health.go`。`main.go` 注册实际检查器和检索服务；向量关闭时依然检查 Embedding。真实进程语料包含健康、受控 Embedding 失败、初始化后的零查询指标。未初始化分支另外通过 Go `httptest` 直接运行 `NewHealthController(nil, nil)`：`/health` 200 `{"message":"健康检查器未初始化","status":"healthy"}`；`/health/metrics` 200 `{"message":"性能指标服务未初始化"}`。不将这两个分支伪装成完整 `main` 的运行结果。
