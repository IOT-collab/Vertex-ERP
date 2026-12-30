using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VertexERP.Data;
using VertexERP.Models;
using VertexERP.Services;

namespace VertexERP.Controllers;

[ApiController, AllowAnonymous, Route("api/integrations/msg91/whatsapp/leave")]
public sealed class WhatsAppLeaveController(ApplicationDbContext db, IOptions<WhatsAppLeaveOptions> leaveOptions,
    IOptions<Msg91WhatsAppOptions> msgOptions) : ControllerBase
{
    private string SenderNumber => string.IsNullOrWhiteSpace(leaveOptions.Value.SenderNumber)
        ? msgOptions.Value.IntegratedNumber : leaveOptions.Value.SenderNumber;
    private bool AuthorizedWebhook()
    {
        var options = leaveOptions.Value;
        var supplied = Request.Headers[WhatsAppLeaveFlow.TokenHeader].ToString();
        return options.Enabled && options.WebhookToken.Length >= 32 && !string.IsNullOrEmpty(supplied)
            && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(options.WebhookToken)),
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(supplied)));
    }

    [HttpPost("delivery"), IgnoreAntiforgeryToken, RequestSizeLimit(65536)]
    public async Task<IActionResult> Delivery(CancellationToken token)
    {
        if (!AuthorizedWebhook()) return Unauthorized();
        JsonDocument document;
        try { document = await JsonDocument.ParseAsync(Request.Body, new JsonDocumentOptions { MaxDepth = 16 }, token); }
        catch (JsonException) { return BadRequest(); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return BadRequest();
            string Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            if (Text("direction") != "1" || Text("integratedNumber") != SenderNumber
                || Text("templateName") != leaveOptions.Value.ManagerTemplateName) return Ok();
            var requestId = Text("requestId"); var uuid = Text("uuid");
            var phone = Msg91WhatsAppService.NormalizePhone(Text("customerNumber"));
            if (!System.Text.RegularExpressions.Regex.IsMatch(requestId, @"^[A-Za-z0-9_-]{1,100}$")
                || uuid.Length is < 1 or > 190 || phone == null) return Ok();
            // The provider report may arrive before the send response is saved.
            if (!await db.WhatsAppLeaveEvents.AnyAsync(e => e.EventKey == "req:" + requestId && e.Kind == "Binding", token))
                return StatusCode(503);
            await WhatsAppLeaveDecisions.BindDeliveryAsync(db, requestId, uuid, phone, token);
            return Ok();
        }
    }

    [HttpPost, IgnoreAntiforgeryToken, RequestSizeLimit(65536)]
    public async Task<IActionResult> Receive(CancellationToken token)
    {
        var options = leaveOptions.Value;
        if (!AuthorizedWebhook()) return Unauthorized();
        JsonDocument document;
        try { document = await JsonDocument.ParseAsync(Request.Body, new JsonDocumentOptions { MaxDepth = 16 }, token); }
        catch (JsonException) { return BadRequest(); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return BadRequest();
            string Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : "";
            var phone = Msg91WhatsAppService.NormalizePhone(Text("customerNumber"));
            var uuid = Text("uuid");
            if (Text("integratedNumber") != SenderNumber || phone == null || string.IsNullOrWhiteSpace(uuid)
                || uuid.Length > 190) return Ok(); // Ignore unrelated or non-message events.
            if (Text("direction") is string direction && direction.Length > 0 && direction != "0") return Ok();
            if (await WhatsAppLeaveDecisions.HandleAsync(db, root, phone, uuid, token)) return Ok();
            var response = WhatsAppLeaveFlow.ResponseJson(root);
            var keyword = Text("contentType").Equals("text", StringComparison.OrdinalIgnoreCase)
                && Text("text").Trim().Equals("leave", StringComparison.OrdinalIgnoreCase);
            if (!keyword && response == null) return Ok();
            var employee = await WhatsAppLeaveFlow.FindEmployeeAsync(db, phone, token);
            if (employee == null) return Ok(); // Never create requests for unknown or ambiguous numbers.
            var key = "in:" + Msg91Delivery.Hash(uuid);
            if (keyword)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "WhatsAppLeaveEvents" ("EventKey","Kind","EmployeeId","Status","CreatedAtUtc","Attempts")
                    VALUES ({key},{"Launch"},{employee.Id},{"Pending"},{DateTime.UtcNow},{0})
                    ON CONFLICT ("EventKey") DO NOTHING
                    """, token);
                return Ok();
            }
            var request = WhatsAppLeaveFlow.ParseForm(response!, employee.Id);
            if (request == null || !await LeaveApprovalWorkflow.ReportingManagerReadyAsync(db, employee))
            {
                await QueueInvalidAsync(key, employee.Id, token);
                return Ok();
            }
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await ExtraLeaveFacility.LockAsync(db, employee.Id);
                var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "WhatsAppLeaveEvents" ("EventKey","Kind","EmployeeId","Status","CreatedAtUtc","Attempts")
                    VALUES ({key},{"Receipt"},{employee.Id},{"Done"},{DateTime.UtcNow},{0})
                    ON CONFLICT ("EventKey") DO NOTHING
                    """, token);
                if (inserted == 0) { await transaction.CommitAsync(token); return; }
                var validationError = await HrLeaveApplications.ErrorAsync(db, request);
                if (validationError != null)
                {
                    db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "invalid:" + key,
                        Kind = "Invalid", EmployeeId = employee.Id });
                    await db.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                    return;
                }
                LeaveApprovalWorkflow.RouteToManager(request, employee);
                db.LeaveRequests.Add(request);
                await db.SaveChangesAsync(token);
                await db.WhatsAppLeaveEvents.Where(e => e.EventKey == key)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.LeaveRequestId, request.Id), token);
                db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "manager:" + request.Id,
                    Kind = "Manager", EmployeeId = employee.ReportingManagerId!.Value, LeaveRequestId = request.Id });
                db.WhatsAppLeaveEvents.Add(new WhatsAppLeaveEvent { EventKey = "status:" + request.Id + ":Pending",
                    Kind = "Status", EmployeeId = employee.Id, LeaveRequestId = request.Id });
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            });
            return Ok();
        }
    }

    private Task<int> QueueInvalidAsync(string key, int employeeId, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WhatsAppLeaveEvents" ("EventKey","Kind","EmployeeId","Status","CreatedAtUtc","Attempts")
            VALUES ({"invalid:" + key},{"Invalid"},{employeeId},{"Pending"},{DateTime.UtcNow},{0})
            ON CONFLICT ("EventKey") DO NOTHING
            """, token);
}
