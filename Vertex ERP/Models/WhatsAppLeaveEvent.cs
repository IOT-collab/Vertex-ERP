using System.ComponentModel.DataAnnotations;

namespace VertexERP.Models;

// Durable inbound deduplication and outbound work, committed with the leave request.
public sealed class WhatsAppLeaveEvent
{
    public long Id { get; set; }
    [MaxLength(200)] public string EventKey { get; set; } = "";
    [MaxLength(20)] public string Kind { get; set; } = "";
    public int? LeaveRequestId { get; set; }
    public int EmployeeId { get; set; }
    [MaxLength(20)] public string Status { get; set; } = "Pending";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    [MaxLength(100)] public string? ErrorCode { get; set; }
}
