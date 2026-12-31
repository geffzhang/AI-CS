# Chat HTTP Core Progress

Task 2: complete (commit 8a6f5fe; 24 focused PostgreSQL tests passed).
Task 3: complete (commit 5befb2f; review approved; 13 targeted and 28 domain tests passed).
Task 4: complete (commits ac12c7c..cbea53b, review clean).
Task 5: complete (cbea53b..09e8d45; Go search and last-message fixes reviewed; focused 12/12).
Task 6: complete (09e8d45..3bd60fe; recovery and lock isolation reviewed, Release clean, 192/192 passed).
Task 7: complete (3bd60fe..a6d90e9; review clean, Release clean, 198/198 passed serially after transient container termination).
Task 8: 9cc0a9d; production replay 152/40 zero differences, chat and health host tests 3/3.
Task 9: Release clean, 198/198 full, isolated empty projection 1/1, Go 136/38 and 158/44, .NET 152/40 zero differences.
Task 6: allocate each MessageId from the sequence before encrypting MessageCreatedPayload, including initial messages. Reuse each EventId for protection and the corresponding aggregate transition.

## Follow-on WebSocket realtime slice

The HTTP-core design above originally deferred WebSockets. The separate [WebSocket realtime plan](../../docs/superpowers/plans/2026-12-31-websocket-realtime-implementation.md) completed Tasks 2–4 in commits `cb40291`, `62786bd`, and `8e6c0af`; Task 5 is now complete. Release build and all .NET tests passed (222/222); focused WebSocket/Redis tests passed (15/15); the Python differential-runner suite passed (18 passed, 5 environment-gated skips); and the production chat HTTP differential remained at 152 scenarios / 40 method-path combinations / zero differences. The acceptance ledger records the results and approved realtime differences. Realtime tests remain separate from the HTTP differential corpus.
