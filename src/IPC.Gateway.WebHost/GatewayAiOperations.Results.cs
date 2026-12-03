using System.Security.Claims;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    internal object ReadSessionResult(ClaimsPrincipal user, string owner, string session, string? id)
    {
        lock (_gate)
        {
            if (id == null)
                return new { operations = _entries.Values.Where(entry => EntryIsVisible(entry) && entry.Operation.Result != null)
                    .OrderByDescending(entry => entry.Operation.ExpiresAt).Take(10).Select(entry => new
                    {
                        entry.Operation.Id, entry.Operation.Kind, entry.Operation.Title, entry.Operation.Target, entry.Operation.Status
                    }).ToArray() };
            if (!_entries.TryGetValue(id, out var entry) || !EntryIsVisible(entry))
                throw new GatewayAiException("AI_OPERATION_NOT_FOUND", "该会话中没有找到此操作结果。", 404);
            var operation = entry.Operation;
            return new { operation.Id, operation.Kind, operation.Title, operation.Target, operation.Status, operation.Result };
        }

        bool EntryIsVisible(Entry entry) => entry.Owner == owner && entry.Session == session && entry.Authorized(user);
    }
}
