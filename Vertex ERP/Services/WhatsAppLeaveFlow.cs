using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VertexERP.Data;
using VertexERP.Models;

namespace VertexERP.Services;

public sealed class WhatsAppLeaveOptions
{
    public bool Enabled { get; set; }
    public string WebhookToken { get; set; } = "";
    public string FlowTemplateName { get; set; } = "";
    public string ManagerTemplateName { get; set; } = "";
    public string StatusTemplateName { get; set; } = "";
    public string CompanyName { get; set; } = "Vertex Power and Automation";
    public string LanguageCode { get; set; } = "en";
    public string Namespace { get; set; } = "";
    public string SenderNumber { get; set; } = "";
    public bool ManagerNamedVariables { get; set; }
    public bool TemplatesVerified { get; set; }
    public bool ApprovalButtonsVerified { get; set; }
}

public static class WhatsAppLeaveFlow
{
    public const string TokenHeader = "X-Vertex-Leave-Webhook-Token";
    public const string FormVersion = "vertex_leave_v1";

    public static string? ResponseJson(JsonElement root)
    {
        // MSG91 can expose the Meta message array as a JSON string.
        if (!root.TryGetProperty("messages", out var messages)) return null;
        JsonDocument? parsed = null;
        try
        {
            if (messages.ValueKind == JsonValueKind.String)
            {
                var value = messages.GetString();
                if (string.IsNullOrWhiteSpace(value)) return null;
                parsed = JsonDocument.Parse(value);
                messages = parsed.RootElement;
            }
            if (messages.ValueKind != JsonValueKind.Array) return null;
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("interactive", out var interactive)
                    || interactive.ValueKind != JsonValueKind.Object || !interactive.TryGetProperty("nfm_reply", out var reply)
                    || reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("response_json", out var response)) continue;
                return response.ValueKind == JsonValueKind.String ? response.GetString() : response.GetRawText();
            }
            return null;
        }
        catch (JsonException) { return null; }
        finally { parsed?.Dispose(); }
    }

    public static LeaveRequest? ParseForm(string json, int employeeId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string Get(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            if (Get("form_version") != FormVersion) return null;
            var type = Get("leave_type");
            var reason = Get("reason").Trim();
            if (!DateOnly.TryParseExact(Get("from_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                || !DateOnly.TryParseExact(Get("to_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
                || from.Year is < 2000 or > 2100 || to.Year is < 2000 or > 2100
                || to.DayNumber - from.DayNumber is < 0 or >= 366) return null;
            var request = new LeaveRequest { EmployeeId = employeeId, LeaveType = type.ToUpperInvariant(), FromDate = from, ToDate = to, Reason = reason };
            if (ExtraLeaveFacility.IsFacilityType(type))
            {
                TimeOnly? start = TimeOnly.TryParseExact(Get("start_time"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? s : null;
                TimeOnly? end = TimeOnly.TryParseExact(Get("end_time"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : null;
                var session = Get("half_session") switch { "First" => "First", "Second" => "Second", _ => null };
                if (!ExtraLeaveFacility.Valid(type, from, to, reason, session, start, end)) return null;
                ExtraLeaveFacility.SetDetails(request, type, session, start, end);
            }
            else if (!LeaveApprovalWorkflow.ValidApplication(type, from, to, reason, false)) return null;
            return request;
        }
        catch (JsonException) { return null; }
    }

    public static async Task<Employee?> FindEmployeeAsync(ApplicationDbContext db, string phone, CancellationToken token)
    {
        // Normalize with the same rules as outgoing messages, and reject ambiguous numbers.
        var employees = await db.Employees.AsNoTracking().Where(e => e.IsActive)
            .Select(e => new { e.Id, e.PhoneNumber }).ToListAsync(token);
        var matches = employees.Where(e => Msg91WhatsAppService.NormalizePhone(e.PhoneNumber) == phone).ToList();
        if (matches.Count != 1 || !await db.AppUsers.AnyAsync(u => u.EmployeeId == matches[0].Id && u.IsActive, token)) return null;
        return await db.Employees.AsNoTracking().SingleAsync(e => e.Id == matches[0].Id && e.IsActive, token);
    }

    public static Task<bool> IsWhatsAppRequestAsync(ApplicationDbContext db, int id) =>
        db.WhatsAppLeaveEvents.AnyAsync(e => e.Kind == "Receipt" && e.LeaveRequestId == id);

    public static async Task QueueNewErpRequestAsync(ApplicationDbContext db, LeaveRequest request)
    {
        db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "erp:" + request.Id,
            Kind = "Receipt", Status = "Done", EmployeeId = request.EmployeeId, LeaveRequestId = request.Id });
        db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "manager:" + request.Id,
            Kind = "Manager", EmployeeId = request.AssignedApproverEmployeeId!.Value, LeaveRequestId = request.Id });
        db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "status:" + request.Id + ":Pending",
            Kind = "Status", EmployeeId = request.EmployeeId, LeaveRequestId = request.Id });
    }

    public static async Task QueueAfterManagerAsync(ApplicationDbContext db, LeaveRequest request)
    {
        if (!await IsWhatsAppRequestAsync(db, request.Id)) return;
        if (request.Status != "Pending")
        {
            QueueStatus(db, request);
            return;
        }
        if (request.ManagerDecision == "Rejected")
        {
            request.Status = "Rejected";
            request.DecidedAtUtc = DateTime.UtcNow;
            request.DecidedByUserId = request.ManagerDecidedByUserId;
            request.DecisionNote = request.ManagerDecisionNote;
            QueueStatus(db, request);
            return;
        }
        await QueueHrAsync(db, request);
    }

    public static async Task QueueHrAsync(ApplicationDbContext db, LeaveRequest request)
    {
        var company = await db.Employees.Where(e => e.Id == request.EmployeeId).Select(e => e.CompanyCode).SingleAsync();
        // HR must be linked to an active employee in the same company.
        if (string.IsNullOrWhiteSpace(company)) return;
        var users = await db.AppUsers.AsNoTracking().Where(u => u.IsActive && u.EmployeeId != null
            && u.Employee != null && u.Employee.IsActive && u.Employee.CompanyCode == company)
            .Select(u => new { u.Role, u.EmployeeId }).ToListAsync();
        foreach (var id in users.Where(u => AccountRoleService.Normalize(u.Role) == AccountRoleService.HR)
            .Select(u => u.EmployeeId!.Value).Distinct().Where(id => id != request.EmployeeId && id != request.AssignedApproverEmployeeId))
            db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = $"hr:{request.Id}:{id}",
                Kind = "HR", EmployeeId = id, LeaveRequestId = request.Id });
    }

    public static void QueueStatus(ApplicationDbContext db, LeaveRequest request) =>
        db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = $"status:{request.Id}:{request.Status}",
            Kind = "Status", EmployeeId = request.EmployeeId, LeaveRequestId = request.Id });
}
