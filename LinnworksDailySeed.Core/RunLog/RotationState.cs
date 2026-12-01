namespace LinnworksDailySeed.RunLog;

public sealed class RotationState
{
    public int CustomerIndex { get; set; }
    public int OrderItemIndex { get; set; }
    public int PurchaseItemIndex { get; set; }
    public int SupplierIndex { get; set; }

    /// <summary>Run date (yyyy-MM-dd) that <see cref="PurchaseOrderSequence"/> belongs to.</summary>
    public string? PurchaseOrderSequenceDate { get; set; }

    /// <summary>Last PO number sequence handed out on <see cref="PurchaseOrderSequenceDate"/>.</summary>
    public int PurchaseOrderSequence { get; set; }
}
