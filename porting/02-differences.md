# 已批准的差异

由 [differences.jsonl](differences.jsonl) 生成。对应的 .NET 测试由后续任务实现；本任务不改变 Go 行为。

| ID | 现象 | 原因 | 决策 | 验证测试 |
|---|---|---|---|---|---|
| C01 | Go AES 只接受 32 字节原文，否则使用硬编码 fallback；README 则记录 64 位 hex。 | 实现与文档格式不一致，fallback 会掩盖密钥缺失或格式错误。 | .NET 必须配置 ENCRYPTION_KEY，接受 64 位 hex 或 32 字节 UTF-8 原文；WebSocket HMAC 继续使用原始 UTF-8 字节。 | EncryptionKeyOptionsTests 和 AgentTokenServiceTests |
| C02 | Go 硬删除用户记录，而事件源不可变。 | 仅删除投影会使用户 PII 仍能从用户事件恢复。 | 敏感用户事件载荷使用每用户 DEK 加密；删除时销毁包装 DEK 并清除投影，只保留不可识别的事件元数据。 | UserErasureIntegrationTests |
| C03 | Go 在提交后使用 goroutine 执行副作用，进程退出可能导致副作用丢失。 | Go 路径没有持久消费者 checkpoint。 | 使用持久、幂等的事件投影消费者，保持用户可见的 HTTP 事件形状不变。 | UserProjectionRestartTests |
| C04 | 新环境不导入 MySQL 或 Milvus 历史数据。 | 已批准目标是全新的 Supabase/PostgreSQL 部署。 | 初始化空投影并只写入新事件，不承诺旧 ID 或历史数据连续性。 | PostgreSqlEventStoreTests |
| C05 | Go 允许缺少 chat 权限的 agent 建立 WebSocket 连接；.NET 对非管理员客服要求 chat 权限。 | .NET 聊天 API 仅允许拥有 chat 权限的非管理员操作会话，WebSocket 不能绕过同一授权边界。 | 接受安全强化：管理员免检，普通客服没有 chat 时返回 403。此行为有意不同于固定版 Go。 | ConversationWebSocketContractTests.AgentSocketRequiresChatPermissionAndOnlineAgentsAreDistinct |
