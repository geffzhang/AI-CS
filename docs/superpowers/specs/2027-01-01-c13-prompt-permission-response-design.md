# C13 Prompt Permission Response Compatibility

## Context

The pinned Go `PUT /agent/prompts` handler checks the caller's `prompts` permission before processing the update. A caller without that permission receives HTTP 403 with `{"error":"权限不足：缺少功能权限 prompts"}`. In .NET, `AdminAccessFilter` runs before the controller action and currently returns an administrator-only error first, so the differential case sees a different 403 body.

The .NET endpoint remains administrator-only. Its existing contract test requires a non-administrator who does have the `prompts` permission to receive the administrator-only denial. The fix must preserve that behavior and must not change other routes using `AdminAccessFilter`.

## Decision

Attach explicit required-permission metadata (`prompts`) to the prompt update action. When `AdminAccessFilter` handles a non-administrator request for an action with this metadata, it checks the caller's current permissions before returning the administrator-only denial:

1. If the required permission is missing, return HTTP 403 with the exact Go error text.
2. If the permission is present, preserve the current HTTP 403 administrator-only response.
3. Administrators continue through the filter unchanged.
4. Actions without this metadata, including `AdminUsersController`, retain existing filter behavior.

The action's existing permission check and command/error mapping remain in place. No global error serializer, Go reference code, `/health` route, or other authorization behavior changes.

## Verification

- Add a regression contract for a non-admin agent without `prompts`, on both root and `/api` routes, asserting the exact Go status and body.
- Preserve the existing contract proving a non-admin with `prompts` is still denied as non-admin.
- Run the focused prompt contract tests, then the current no-health differential suite against a fresh disposable .NET API and database. C13 should disappear; C07 and C09 remain approved differences.
- Keep the production `/health` 404 documented and out of scope.
