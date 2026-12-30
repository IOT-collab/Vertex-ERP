using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VertexERP.Data;
using VertexERP.Models;

namespace VertexERP.Services;

public sealed class WhatsAppLeaveSender(HttpClient client, IOptions<WhatsAppLeaveOptions> leave,
    IOptions<Msg91WhatsAppOptions> msg)
{
    private string SenderNumber => string.IsNullOrWhiteSpace(leave.Value.SenderNumber) ? msg.Value.IntegratedNumber : leave.Value.SenderNumber;
    public bool Ready => leave.Value.Enabled && leave.Value.TemplatesVerified && leave.Value.ApprovalButtonsVerified && leave.Value.WebhookToken.Length >= 32
        && !string.IsNullOrWhiteSpace(msg.Value.AuthKey)
        && Regex.IsMatch(leave.Value.FlowTemplateName, @"^[a-z0-9_]{1,100}$")
        && Regex.IsMatch(leave.Value.ManagerTemplateName, @"^[a-z0-9_]{1,100}$")
        && Regex.IsMatch(leave.Value.StatusTemplateName, @"^[a-z0-9_]{1,100}$")
        && Regex.IsMatch(leave.Value.Namespace, @"^[0-9a-fA-F]{8}_[0-9a-fA-F]{4}_[0-9a-fA-F]{4}_[0-9a-fA-F]{4}_[0-9a-fA-F]{12}$")
        && Regex.IsMatch(leave.Value.LanguageCode, @"^[a-z]{2,3}(?:_[A-Za-z0-9]{2,8})*$")
        && Regex.IsMatch(SenderNumber, @"^[1-9][0-9]{10,14}$");

    // No automatic retry after an uncertain submission, to avoid duplicate messages.
    public async Task<string> SendAsync(string template, string phone, string[] values, CancellationToken token)
        => (await SendWithIdAsync(template, phone, values, false, token)).Status;

    public async Task<(string Status, string? RequestId)> SendWithIdAsync(string template, string phone, string[] values,
        bool approvalButtons, CancellationToken token)
    {
        if (!Ready) return ("Disabled", null);
        if (approvalButtons && leave.Value.ManagerNamedVariables && values.Length != 5) return ("Failed", null);
        var components = values.Select((value, index) => (Key: approvalButtons && leave.Value.ManagerNamedVariables
                ? "body_var_" + (index + 1) : "body_" + (index + 1),
            Value: approvalButtons && leave.Value.ManagerNamedVariables
                ? (object)new { type = "text", value, parameter_name = "var_" + (index + 1) }
                : new { type = "text", value }))
            .ToDictionary(x => x.Key, x => x.Value);
        if (!approvalButtons && string.Equals(template, leave.Value.FlowTemplateName, StringComparison.Ordinal))
            components["button_1"] = new { subtype = "flow", type = "action", value = new Dictionary<string, object>() };
        if (approvalButtons)
        {
            components["button_1"] = new { subtype = "quick_reply", type = "text", value = "Approve" };
            components["button_2"] = new { subtype = "quick_reply", type = "text", value = "Reject" };
        }
        var body = new { integrated_number = SenderNumber, content_type = "template",
            payload = new { messaging_product = "whatsapp", type = "template", template = new { name = template,
                language = new { code = leave.Value.LanguageCode, policy = "deterministic" }, @namespace = leave.Value.Namespace,
                to_and_components = new[] { new { to = new[] { phone }, components } } } } };
        using var request = new HttpRequestMessage(HttpMethod.Post, Msg91WhatsAppOptions.DefaultApiUrl);
        request.Headers.Add("authkey", msg.Value.AuthKey);
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = JsonContent.Create(body);
        try
        {
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return ((int)response.StatusCode >= 500 ? "NeedsReview" : "Failed", null);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ("NeedsReview", null);
            if (root.TryGetProperty("hasError", out var error) && error.ValueKind == JsonValueKind.True) return ("Failed", null);
            return root.TryGetProperty("request_id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is string requestId && Regex.IsMatch(requestId, @"^[A-Za-z0-9_-]{1,100}$")
                ? ("Accepted", requestId) : ("NeedsReview", null);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { return ("NeedsReview", null); }
    }

    public async Task<string> SendInvalidAsync(string phone, CancellationToken token)
    {
        if (!Ready) return "Disabled";
        const string text = "Your leave request was not saved. Check the dates, leave balance and half-day or short-leave details. Contact HR if your reporting manager is not configured.";
        return await SendSessionTextAsync(phone, text, token);
    }

    public async Task<string> SendSessionTextAsync(string phone, string text, CancellationToken token)
    {
        if (!Ready) return "Disabled";
        var url = "https://control.msg91.com/api/v5/whatsapp/whatsapp-outbound-message?integrated_number="
            + Uri.EscapeDataString(SenderNumber) + "&recipient_number=" + Uri.EscapeDataString(phone)
            + "&content_type=text&text=" + Uri.EscapeDataString(text);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("authkey", msg.Value.AuthKey);
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await client.SendAsync(request, token);
            return response.IsSuccessStatusCode ? "Accepted" : "Failed";
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return "NeedsReview"; }
    }
}

public sealed class WhatsAppLeaveWorker(IServiceScopeFactory scopes, ILogger<WhatsAppLeaveWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<WhatsAppLeaveSender>();
                if (sender.Ready)
                {
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var config = scope.ServiceProvider.GetRequiredService<IOptions<WhatsAppLeaveOptions>>().Value;
                    var item = await ClaimAsync(db, stoppingToken);
                    if (item != null)
                    {
                        string? phone = null;
                        string template = config.FlowTemplateName;
                        string[] values = [];
                        var invalid = item.Kind == "Invalid";
                        if (item.Kind == "Launch")
                        {
                            var employee = await db.Employees.AsNoTracking().SingleOrDefaultAsync(e => e.Id == item.EmployeeId && e.IsActive, stoppingToken);
                            phone = Msg91WhatsAppService.NormalizePhone(employee?.PhoneNumber);
                        }
                        else if (item.Kind is "Manager" or "HR" && item.LeaveRequestId.HasValue)
                        {
                            var request = await db.LeaveRequests.AsNoTracking().Include(r => r.Employee)
                                .SingleOrDefaultAsync(r => r.Id == item.LeaveRequestId && r.Status == "Pending", stoppingToken);
                            if (request != null && (item.Kind == "Manager"
                                ? request.ApprovalLevel != "Manager" || request.AssignedApproverEmployeeId != item.EmployeeId
                                : request.ApprovalLevel != "HR/Admin" || !LeaveApprovalWorkflow.HasManagerReview(request))) request = null;
                            var manager = await db.Employees.AsNoTracking().SingleOrDefaultAsync(e => e.Id == item.EmployeeId && e.IsActive, stoppingToken);
                            if (item.Kind == "HR" && request != null && manager != null
                                && (string.IsNullOrWhiteSpace(request.Employee.CompanyCode) || manager.CompanyCode != request.Employee.CompanyCode
                                    || !await db.AppUsers.AnyAsync(u => u.IsActive && u.EmployeeId == manager.Id
                                        && (u.Role == "HR" || u.Role == "Hr" || u.Role == "hr"), stoppingToken)))
                                manager = null;
                            phone = request == null ? null : Msg91WhatsAppService.NormalizePhone(manager?.PhoneNumber);
                            template = config.ManagerTemplateName;
                            if (request != null)
                                values = [request.Reason, request.FromDate == request.ToDate ? $"{request.FromDate:dd MMM yyyy}"
                                    : $"{request.FromDate:dd MMM yyyy} to {request.ToDate:dd MMM yyyy}", request.LeaveType,
                                    config.CompanyName, request.Employee.FullName];
                        }
                        else if (item.Kind == "Status" && item.LeaveRequestId.HasValue)
                        {
                            var request = await db.LeaveRequests.AsNoTracking().Include(r => r.Employee)
                                .SingleOrDefaultAsync(r => r.Id == item.LeaveRequestId && r.EmployeeId == item.EmployeeId, stoppingToken);
                            if (request != null && item.EventKey != $"status:{request.Id}:{request.Status}") request = null;
                            phone = request?.Employee.IsActive == true ? Msg91WhatsAppService.NormalizePhone(request.Employee.PhoneNumber) : null;
                            template = config.StatusTemplateName;
                            if (request != null) values = [request.Employee.FullName, request.Status, request.LeaveType,
                                $"{request.FromDate:dd MMM yyyy} to {request.ToDate:dd MMM yyyy}"];
                        }
                        else if (invalid)
                        {
                            var employee = await db.Employees.AsNoTracking().SingleOrDefaultAsync(e => e.Id == item.EmployeeId && e.IsActive, stoppingToken);
                            phone = Msg91WhatsAppService.NormalizePhone(employee?.PhoneNumber);
                        }
                        if (item.Kind == "ReasonPrompt")
                        {
                            var employee = await db.Employees.AsNoTracking().SingleOrDefaultAsync(e => e.Id == item.EmployeeId && e.IsActive, stoppingToken);
                            phone = Msg91WhatsAppService.NormalizePhone(employee?.PhoneNumber);
                        }
                        if (item.Kind == "DecisionAck")
                        {
                            var employee = await db.Employees.AsNoTracking().SingleOrDefaultAsync(e => e.Id == item.EmployeeId && e.IsActive, stoppingToken);
                            phone = Msg91WhatsAppService.NormalizePhone(employee?.PhoneNumber);
                        }
                        if (phone == null) item.Status = "Skipped";
                        else if (invalid) item.Status = await sender.SendInvalidAsync(phone, stoppingToken);
                        else if (item.Kind == "ReasonPrompt")
                            item.Status = await sender.SendSessionTextAsync(phone, "To reject, reply with REASON " + item.EventKey["prompt:".Length..] + " followed by your reason. Example: REASON <code> Team coverage unavailable.", stoppingToken);
                        else if (item.Kind == "DecisionAck")
                            item.Status = await sender.SendSessionTextAsync(phone, "Your leave decision was recorded as " + item.ErrorCode + " in Vertex ERP.", stoppingToken);
                        else if (item.Kind is "Manager" or "HR")
                        {
                            var result = await sender.SendWithIdAsync(template, phone, values, true, stoppingToken);
                            item.Status = result.Status;
                            if (result.RequestId != null)
                                db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "req:" + result.RequestId,
                                    Kind = "Binding", Status = "Done", EmployeeId = item.EmployeeId, LeaveRequestId = item.LeaveRequestId,
                                    ErrorCode = item.Kind });
                        }
                        else item.Status = await sender.SendAsync(template, phone, values, stoppingToken);
                        await db.SaveChangesAsync(CancellationToken.None);
                        continue;
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogError("WhatsApp leave worker failed ({ErrorType})", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private static async Task<WhatsAppLeaveEvent?> ClaimAsync(ApplicationDbContext db, CancellationToken token)
    {
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            // An interrupted submission may already have reached the provider.
            var stale = DateTime.UtcNow.AddMinutes(-5);
            await db.WhatsAppLeaveEvents.Where(x => x.Status == "Processing" && x.CreatedAtUtc < stale)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "NeedsReview"), token);
            var item = await db.WhatsAppLeaveEvents.FromSqlRaw("""
                SELECT * FROM "WhatsAppLeaveEvents" WHERE "Status" = 'Pending'
                AND "Kind" IN ('Launch','Manager','HR','Status','Invalid','ReasonPrompt','DecisionAck') ORDER BY "Id" LIMIT 1 FOR UPDATE SKIP LOCKED
                """).FirstOrDefaultAsync(token);
            if (item != null)
            {
                item.Status = "Processing";
                item.Attempts++;
                item.CreatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(token);
            }
            await transaction.CommitAsync(token);
            return item;
        });
    }
}
