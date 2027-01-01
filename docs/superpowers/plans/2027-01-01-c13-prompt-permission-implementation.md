# C13 Prompt Permission Response Compatibility Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the .NET prompt-update endpoint return the pinned Go 403 error body when a non-admin caller lacks the `prompts` permission, without changing its admin-only rule.

**Architecture:** Add explicit permission metadata to the prompt update action. `AdminAccessFilter` will use that metadata only for the prompt route: missing permission returns the Go-compatible body, while a non-admin with the permission still receives the existing administrator-only denial. Other actions using the filter remain unchanged.

**Tech Stack:** .NET 10, ASP.NET Core MVC, xUnit, PostgreSQL Testcontainers, PowerShell differential runner.

## Global Constraints

- The pinned Go response is HTTP 403 with `{"error":"权限不足：缺少功能权限 prompts"}`.
- Prompt updates remain administrator-only; a non-admin with `prompts` permission must still receive the existing administrator-only 403.
- Do not change `AdminUsersController` authorization behavior or the Go reference.
- Keep production `/health` out of scope and exclude `health` from this target replay.
- Do not add a C13 ignore rule; resolve C13 by making the response match Go.

---

### Task 1: Match the prompt permission-denial contract

**Files:**
- Modify: `backend-dotnet\tests\AiCs.Api.ContractTests\PromptSettingsContractTests.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Authorization\AdminAccessFilter.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Controllers\PromptsController.cs`
- Modify: `porting\differences.jsonl`
- Modify: `porting\03-acceptance.md`
- Modify: `docs\superpowers\plans\2026-12-31-ai-meai-chat-implementation.md`

**Interfaces:**
- Consumes: `AdminAccessFilter` reads the authenticated caller through `IUserQueries.FindAuthenticatedUserByIdAsync`.
- Produces: `AdminAccessPermissionAttribute(string permission)` supplies action metadata; the prompt update action declares `"prompts"`.
- Preserves: `PromptWritesRequireAnAdministratorEvenWithPromptsPermission` continues asserting administrator-only denial for an agent who has that permission.

- [x] **Step 1: Add a failing root-and-api contract**

Add this test to `PromptSettingsContractTests`:

```csharp
[Theory]
[InlineData("")]
[InlineData("/api")]
public async Task PromptWritesWithoutPromptsPermissionReturnFeaturePermissionError(string prefix)
{
    await using var factory = fixture.CreateFactory();
    using var client = factory.CreateClient();
    var userId = await ConversationControllerContractTests.SignInAsync(factory, client, "chat");

    var denied = await ConversationControllerContractTests.JsonAsync(
        await client.PutAsJsonAsync(
            $"{prefix}/agent/prompts",
            new { user_id = userId, key = "ai_fail_reply", content = "custom" }),
        HttpStatusCode.Forbidden);
    Assert.Equal("权限不足：缺少功能权限 prompts", denied.GetProperty("error").GetString());
}
```

- [x] **Step 2: Run the contract and confirm RED**

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter "FullyQualifiedName~PromptWritesWithoutPromptsPermissionReturnFeaturePermissionError" -v minimal
```

Expected: both cases fail because `AdminAccessFilter` returns `权限不足，只有管理员才能执行此操作` before the action's permission check.

- [x] **Step 3: Add endpoint-specific permission metadata**

In `AdminAccessFilter.cs`, add:

```csharp
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class AdminAccessPermissionAttribute(string permission) : Attribute
{
    public string Permission { get; } = permission;
}
```

For a non-admin caller, inspect `context.ActionDescriptor.EndpointMetadata` for one `AdminAccessPermissionAttribute`. If it exists and `caller.Value.Permissions` does not contain its `Permission` using `StringComparer.Ordinal`, set the result to HTTP 403 with `权限不足：缺少功能权限 {permission}` and return. Otherwise preserve the current administrator-only result. Leave the admin branch and all existing identity/error handling unchanged.

On `PromptsController.Update`, add `[AdminAccessPermission("prompts")]` alongside the existing `ServiceFilter`. Do not remove the filter or the action's existing `AgentPermissionSupport.RequireAsync` call.

- [x] **Step 4: Run focused prompt contract tests**

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter "FullyQualifiedName~PromptSettingsContractTests" -v minimal
```

Expected: 5 tests pass: the existing root and `/api` prompt route cases, the existing administrator-only denial for an agent with `prompts`, and the two new Go-compatible denials.

- [x] **Step 5: Build the Release solution**

Run:

```powershell
dotnet build backend-dotnet\AiCs.slnx -c Release
```

Expected: exit 0, zero warnings, and zero errors.

- [x] **Step 6: Replay the current no-health differential suite**

Run against a newly reset loopback API instance. Set `AI_CS_BASE_URI`, `ADMIN_PASSWORD`, `IDENTITY_DIFF_AGENT_PASSWORD`, `IDENTITY_DIFF_NEW_PASSWORD`, `IDENTITY_DIFF_WRONG_PASSWORD`, `IDENTITY_DIFF_RESET1_PASSWORD`, and `IDENTITY_DIFF_RESET2_PASSWORD` to distinct temporary values; set `ENCRYPTION_KEY` to a temporary 32-byte key and `IDENTITY_DIFF_DISPOSABLE=1`. The admin username is `identity-fixture-admin`. Run:

```powershell
pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Verify -BaseUri $env:AI_CS_BASE_URI -Suite auth,users,profile,conversations,messages,ai-configs,ai-prompts,ai-chat
```

Expected: 234 scenario executions and 56 normalized method/path combinations. C13 disappears; the remaining 90 raw differences are only the previously approved C07 and C09 cases, so the strict runner exits 1 while the zero-unapproved-difference gate passes. Do not include `health`.

- [x] **Step 7: Record the resolved difference and current acceptance**

Update the C13 entry in `porting\differences.jsonl` to state that the permission-denial response is resolved by the prompt-specific permission check; do not create an ignore rule. Update `porting\03-acceptance.md` with the current replay counts and 90 approved differences. Update Task 7 Step 5's command in `docs\superpowers\plans\2026-12-31-ai-meai-chat-implementation.md` to exclude `health`, preserving the recorded `/health` 404 as out of scope.

- [x] **Step 8: Run full Release tests and compare to baseline**

Run:

```powershell
dotnet test backend-dotnet\AiCs.slnx -c Release
```

Expected: 290 tests execute; the known pre-existing `ConversationCommandServiceTests.InvalidInitializationIsRejected(visitorId: 7, mode: "ai", code: "conversation.ai.unsupported")` failure remains the only failure. Any additional failure blocks completion.

- [x] **Step 9: Commit the verified compatibility fix**

Do not stage the pre-existing untracked Task 7 implementation plan. Stage only the implementation, tests, difference ledger, and acceptance record:

```powershell
git add -- backend-dotnet\tests\AiCs.Api.ContractTests\PromptSettingsContractTests.cs backend-dotnet\src\AiCs.Api\Authorization\AdminAccessFilter.cs backend-dotnet\src\AiCs.Api\Controllers\PromptsController.cs porting\differences.jsonl porting\03-acceptance.md
git commit -m "fix: match Go prompt permission denial" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Recorded commit: `f505b84`.
