using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VertexERP.Data;
using VertexERP.Models;

namespace VertexERP.Services;

public static class WhatsAppLeaveDecisions
{
    public static string? ButtonAction(JsonElement root)
    {
        if (!root.TryGetProperty("button", out var button)) return null;
        JsonDocument? doc = null;
        try
        {
            if (button.ValueKind == JsonValueKind.String)
            {
                if (string.IsNullOrWhiteSpace(button.GetString())) return null;
                doc = JsonDocument.Parse(button.GetString()!);
                button = doc.RootElement;
            }
            if (button.ValueKind != JsonValueKind.Object || !button.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.String) return null;
            return payload.GetString() switch { "Approve" => "Approved", "Reject" => "Rejected", _ => null };
        }
        catch (JsonException) { return null; }
        finally { doc?.Dispose(); }
    }

    public static string ReplyMessageId(JsonElement root)
    {
        if (root.TryGetProperty("replyMsgId", out var id) && id.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(id.GetString())) return id.GetString()!;
        // Some webhook configurations expose the original Meta context inside messages.
        if (!root.TryGetProperty("messages", out var messages)) return "";
        JsonDocument? doc = null;
        try
        {
            if (messages.ValueKind == JsonValueKind.String)
            {
                doc = JsonDocument.Parse(messages.GetString() ?? "null");
                messages = doc.RootElement;
            }
            if (messages.ValueKind != JsonValueKind.Array) return "";
            foreach (var message in messages.EnumerateArray())
                if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("context", out var context)
                    && context.ValueKind == JsonValueKind.Object && context.TryGetProperty("id", out var contextId)
                    && contextId.ValueKind == JsonValueKind.String) return contextId.GetString() ?? "";
            return "";
        }
        catch (JsonException) { return ""; }
        finally { doc?.Dispose(); }
    }

    public static async Task BindDeliveryAsync(ApplicationDbContext db, string requestId, string uuid, string phone,
        CancellationToken token)
    {
        var binding = await db.WhatsAppLeaveEvents.AsNoTracking().SingleOrDefaultAsync(e =>
            e.EventKey == "req:" + requestId && e.Kind == "Binding", token);
        if (binding?.LeaveRequestId == null) return;
        var employee = await db.Employees.AsNoTracking().SingleOrDefaultAsync(e => e.Id == binding.EmployeeId && e.IsActive, token);
        if (Msg91WhatsAppService.NormalizePhone(employee?.PhoneNumber) != phone) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WhatsAppLeaveEvents" ("EventKey","Kind","EmployeeId","LeaveRequestId","Status","CreatedAtUtc","Attempts","ErrorCode")
            VALUES ({"meta:" + uuid},{"MessageBinding"},{binding.EmployeeId},{binding.LeaveRequestId},{"Done"},{DateTime.UtcNow},{0},{binding.ErrorCode})
            ON CONFLICT ("EventKey") DO NOTHING
            """, token);
    }

    public static async Task<bool> HandleAsync(ApplicationDbContext db, JsonElement root, string phone, string uuid,
        CancellationToken token)
    {
        string Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var action = ButtonAction(root);
        var replyId = ReplyMessageId(root);
        var text = Text("text").Trim();
        var reasonMatch = Regex.Match(text, @"^REASON ([a-f0-9]{32})\s+(.{1,500})$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        if (action == null && !reasonMatch.Success) return false;
        if (action != null && (replyId.Length is < 1 or > 190)) return true;
        var binding = await db.WhatsAppLeaveEvents.AsNoTracking().SingleOrDefaultAsync(e => action != null
            ? e.EventKey == "meta:" + replyId && e.Kind == "MessageBinding"
            : e.EventKey == "reason:" + reasonMatch.Groups[1].Value && e.Kind == "Reason", token);
        if (binding?.LeaveRequestId == null || action == null && (binding.Status != "Awaiting"
            || binding.CreatedAtUtc < DateTime.UtcNow.AddMinutes(-15))) return true;

        var employee = await WhatsAppLeaveFlow.FindEmployeeAsync(db, phone, token);
        if (employee == null || employee.Id != binding.EmployeeId) return true;
        var ownerId = await db.LeaveRequests.Where(r => r.Id == binding.LeaveRequestId)
            .Select(r => (int?)r.EmployeeId).SingleOrDefaultAsync(token);
        if (ownerId == null) return true;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await ExtraLeaveFacility.LockAsync(db, ownerId.Value);
            var request = await db.LeaveRequests.Include(r => r.Employee)
                .SingleOrDefaultAsync(r => r.Id == binding.LeaveRequestId, token);
            if (request == null || request.Status != "Pending" || request.EmployeeId == employee.Id) return;
            var stage = binding.ErrorCode;
            var user = await FindApproverAsync(db, employee, request, stage, token);
            if (user == null) return;
            var receiptKey = "in:" + Msg91Delivery.Hash(uuid);
            if (await db.WhatsAppLeaveEvents.AnyAsync(e => e.EventKey == receiptKey, token)) return;
            if (action == null)
            {
                var pending = await db.WhatsAppLeaveEvents.SingleOrDefaultAsync(e => e.Id == binding.Id && e.Status == "Awaiting", token);
                if (pending == null || pending.CreatedAtUtc < DateTime.UtcNow.AddMinutes(-15)) return;
                pending.Status = "Done";
                action = "Rejected";
            }
            else if (action == "Rejected")
            {
                var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "reason:" + code, Kind = "Reason",
                    Status = "Awaiting", EmployeeId = employee.Id, LeaveRequestId = request.Id, ErrorCode = stage });
                db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "prompt:" + code, Kind = "ReasonPrompt",
                    EmployeeId = employee.Id, LeaveRequestId = request.Id });
            }
            if (action == "Approved" || reasonMatch.Success)
            {
                var note = reasonMatch.Success ? reasonMatch.Groups[2].Value.Trim() : null;
                if (reasonMatch.Success && string.IsNullOrWhiteSpace(note)) return;
                if (stage == "Manager")
                {
                    if (!LeaveApprovalWorkflow.DecideManager(request, action, user.Id, user.FullName, note)) return;
                    await WhatsAppLeaveFlow.QueueAfterManagerAsync(db, request);
                }
                else if (stage == "HR")
                {
                    if (!LeaveApprovalWorkflow.DecideFinal(request, action, user.Id, note)) return;
                    if (request.Status != "Pending") WhatsAppLeaveFlow.QueueStatus(db, request);
                }
                else return;
                db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "ack:" + Msg91Delivery.Hash(uuid),
                    Kind = "DecisionAck", EmployeeId = employee.Id, LeaveRequestId = request.Id, ErrorCode = action });
            }
            db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = receiptKey, Kind = "DecisionReceipt",
                Status = "Done", EmployeeId = employee.Id, LeaveRequestId = request.Id });
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        });
        return true;
    }

    private static async Task<AppUser?> FindApproverAsync(ApplicationDbContext db, Employee employee, LeaveRequest request,
        string? stage, CancellationToken token)
    {
        if (stage == "Manager" && (request.ApprovalLevel != "Manager" || request.AssignedApproverEmployeeId != employee.Id)) return null;
        if (stage == "HR" && (request.ApprovalLevel != "HR/Admin" || !LeaveApprovalWorkflow.HasManagerReview(request) || employee.Id == request.AssignedApproverEmployeeId
            || string.IsNullOrWhiteSpace(request.Employee.CompanyCode) || employee.CompanyCode != request.Employee.CompanyCode)) return null;
        if (stage is not ("Manager" or "HR")) return null;
        var users = await db.AppUsers.AsNoTracking().Where(u => u.IsActive && u.EmployeeId == employee.Id).ToListAsync(token);
        return users.FirstOrDefault(u => stage == "HR" ? AccountRoleService.Normalize(u.Role) == AccountRoleService.HR
            : AccountRoleService.EffectiveRole(u.Role, true) == AccountRoleService.Manager);
    }
}
