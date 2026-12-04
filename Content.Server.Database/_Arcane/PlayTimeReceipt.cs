// Arcane-Start
using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Content.Server.Database;

/// <summary>
/// Last accepted snapshot of one session contribution, or a completed administrative action.
/// Kept while its operation ID can still be retried.
/// </summary>
[Table("arcane_play_time_receipt")]
public sealed class PlayTimeReceipt
{
    public Guid OperationId { get; set; }
    [Required]
    public string Tracker { get; set; } = null!;
    public Guid PlayerId { get; set; }
    public int Kind { get; set; }
    public long Sequence { get; set; }
    public long ValueTicks { get; set; }
}
// Arcane-End
