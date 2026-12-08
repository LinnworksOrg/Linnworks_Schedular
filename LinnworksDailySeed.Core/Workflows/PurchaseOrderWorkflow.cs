using LinnworksDailySeed.Catalog;
using LinnworksDailySeed.Linnworks;
using LinnworksDailySeed.Models;
using LinnworksDailySeed.RunLog;
using LinnworksDailySeed.Scenarios;

namespace LinnworksDailySeed.Workflows;

public sealed class PurchaseOrderWorkflow
{
    private readonly LinnworksClient _client;
    private readonly IRunLogStore _runLogStore;
    private readonly ILogger<PurchaseOrderWorkflow> _logger;

    public PurchaseOrderWorkflow(
        LinnworksClient client,
        IRunLogStore runLogStore,
        ILogger<PurchaseOrderWorkflow> logger)
    {
        _client = client;
        _runLogStore = runLogStore;
        _logger = logger;
    }

    public async Task EnsurePurchaseOrdersAsync(
        DateOnly runDate,
        ResolvedCatalog catalog,
        DailyRunRecord run,
        CancellationToken cancellationToken)
    {
        var prefix = string.IsNullOrWhiteSpace(run.ReferencePrefix)
            ? $"AUTO-{runDate:yyyyMMdd}"
            : run.ReferencePrefix;
        var rotation = _runLogStore.LoadRotation();

        // Walk suppliers and SKUs in GUID order rather than name/SKU order, so consecutive POs land on
        // unrelated suppliers and items instead of alphabetical neighbours (100238, 100239, ...).
        var picker = new PurchasePicker(
            catalog.Suppliers.OrderBy(s => s.pkSupplierID).ToList(),
            catalog.Items.OrderBy(i => i.StockItemId).ToList(),
            run.PurchaseOrders.Where(p => p.SupplierId.HasValue).Select(p => p.SupplierId!.Value),
            run.PurchaseOrders.SelectMany(p => p.StockItemIds));

        foreach (var spec in DailyScenarioPlan.PurchaseOrders)
        {
            for (var i = 1; i <= spec.Count; i++)
            {
                var reference = $"{prefix}-{spec.ScenarioId}-{i:00}";
                var existing = run.PurchaseOrders.FirstOrDefault(p => p.Reference == reference);
                if (existing is not null && IsComplete(existing))
                {
                    _logger.LogInformation("Skipping existing {Scenario} {Reference}", spec.ScenarioId, reference);
                    continue;
                }

                existing ??= new PurchaseOrderRunItem
                {
                    ScenarioId = spec.ScenarioId,
                    AlsoCovers = "PO-PENDING, PO-ADD-LINE, PO-OPEN",
                    Reference = reference
                };
                existing.ScenarioId = spec.ScenarioId;
                existing.AlsoCovers = "PO-PENDING, PO-ADD-LINE, PO-OPEN";
                if (!run.PurchaseOrders.Contains(existing))
                {
                    run.PurchaseOrders.Add(existing);
                }

                try
                {
                    await CreateOneAsync(runDate, catalog, spec, existing, i, rotation, picker, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    existing.Status = "Failed";
                    existing.Error = ex.Message;
                    run.Errors.Add($"PO {reference}: {ex.Message}");
                    _logger.LogError(ex, "Failed purchase order {Reference}", reference);
                }

                _runLogStore.SaveRotation(rotation);
                _runLogStore.Save(run);
            }
        }
    }

    private async Task CreateOneAsync(
        DateOnly runDate,
        ResolvedCatalog catalog,
        PurchaseScenarioSpec spec,
        PurchaseOrderRunItem existing,
        int slot,
        RotationState rotation,
        PurchasePicker picker,
        CancellationToken cancellationToken)
    {
        if (existing.PurchaseId is { } previousId
            && await TryResumeAsync(previousId, catalog, spec, existing, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var supplierIndex = rotation.SupplierIndex;
        var itemIndex = rotation.PurchaseItemIndex;
        Supplier supplier;
        CurrencyConversionRate currency;
        if (spec.ForeignCurrency)
        {
            var fx = catalog.NonBaseCurrency(slot)
                ?? throw new InvalidOperationException(
                    "PO-FX needs a non-base currency in Linnworks (a conversion rate other than 1).");
            currency = fx;
            // Rotate across every supplier that trades in the FX currency, not always the first one.
            supplier = picker.NextSupplier(ref supplierIndex, s =>
                           string.Equals(s.Currency, fx.Currency, StringComparison.OrdinalIgnoreCase))
                       ?? picker.NextSupplier(ref supplierIndex)!;
        }
        else
        {
            supplier = picker.NextSupplier(ref supplierIndex)!;
            currency = catalog.RateFor(supplier.Currency, supplierIndex);
        }

        var lines = picker.TakeItems(ref itemIndex, spec.LineCount);
        rotation.SupplierIndex = supplierIndex;
        rotation.PurchaseItemIndex = itemIndex;
        existing.SupplierId = supplier.pkSupplierID;
        existing.SupplierName = supplier.SupplierName;
        existing.StockItemIds = lines.Select(l => l.StockItemId).ToList();
        existing.Skus = lines.Select(l => l.ItemNumber ?? "").ToList();
        // Linnworks does not generate a PO number for API-created purchase orders, so the seeder
        // supplies a short, alphanumeric one (PO + yyMMdd + 2-digit sequence, e.g. PO26120101).
        // Accounting connectors reject long references, so keep it well under ~20 characters.
        existing.PurchaseOrderNumber = NextPurchaseOrderNumber(runDate, rotation);
        var postage = spec.Postage ? 15d : 0d;
        var shippingTax = spec.Postage ? 20d : 0d;
        _logger.LogInformation(
            "Creating {Scenario} ({Key}) supplier={Supplier} skus={Skus} currency={Currency} qty={Qty}",
            spec.ScenarioId,
            existing.Reference,
            supplier.SupplierName,
            string.Join(",", existing.Skus),
            currency.Currency,
            spec.Quantity);

        // The AUTO-... reference stays in the run log only, as the resume key; it is never sent to Linnworks.
        var purchaseId = await _client.CreatePurchaseOrderInitialAsync(
            new CreatePurchaseOrderInitialParameter
            {
                fkSupplierId = supplier.pkSupplierID,
                fkLocationId = catalog.Location.StockLocationId,
                DateOfPurchase = DateTime.UtcNow.Date,
                QuotedDeliveryDate = DateTime.UtcNow.Date.AddDays(1),
                ExternalInvoiceNumber = existing.PurchaseOrderNumber,
                PostagePaid = postage,
                Currency = currency.Currency,
                ShippingTaxRate = shippingTax,
                ConversionRate = currency.ConversionRate,
                SupplierReferenceNumber = ""
            },
            cancellationToken).ConfigureAwait(false);
        existing.PurchaseId = purchaseId;

        // Read the header back and fail the PO if Linnworks did not keep the number we sent.
        var header = (await _client.GetPurchaseOrderAsync(purchaseId, cancellationToken).ConfigureAwait(false))
            .PurchaseOrderHeader;
        var savedNumber = header?.ExternalInvoiceNumber?.Trim();
        if (!string.Equals(savedNumber, existing.PurchaseOrderNumber, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Purchase order {purchaseId} was saved with PO number '{savedNumber}' instead of '{existing.PurchaseOrderNumber}'.");
        }

        _logger.LogInformation(
            "Created PO {PoNumber} ({Key}, {PurchaseId})",
            existing.PurchaseOrderNumber,
            existing.Reference,
            purchaseId);

        var poLabel = existing.PurchaseOrderNumber;

        var added = new List<PurchaseOrderItem>();
        foreach (var stockItem in lines)
        {
            var response = await _client.AddPurchaseOrderItemAsync(
                new AddPurchaseOrderItemParameter
                {
                    pkPurchaseId = purchaseId,
                    fkStockItemId = stockItem.StockItemId,
                    Qty = spec.Quantity,
                    Cost = stockItem.PurchasePrice > 0 ? stockItem.PurchasePrice : 1,
                    TaxRate = stockItem.TaxRate,
                    PackQuantity = 1,
                    PackSize = 1,
                    Delivered = 0
                },
                cancellationToken).ConfigureAwait(false);

            var line = response.ResolvedItem;
            if (line is null || line.pkPurchaseItemId == Guid.Empty)
            {
                line = await ResolveAddedLineAsync(purchaseId, stockItem.StockItemId, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (line is null || line.pkPurchaseItemId == Guid.Empty)
            {
                throw new InvalidOperationException(
                    $"Add_PurchaseOrderItem did not return a line id for {stockItem.ItemNumber}.");
            }

            added.Add(line);
        }

        if (spec.AdditionalCost)
        {
            await AddLandedCostAsync(purchaseId, poLabel, poLabel, currency, cancellationToken)
                .ConfigureAwait(false);
        }

        await _client.ChangePurchaseOrderStatusAsync(
            new ChangePurchaseOrderStatusParameter
            {
                pkPurchaseId = purchaseId,
                status = "OPEN"
            },
            cancellationToken).ConfigureAwait(false);

        await DeliverAsync(spec, purchaseId, added, lines, existing, poLabel, cancellationToken)
            .ConfigureAwait(false);

        existing.Error = null;
        _logger.LogInformation(
            "Finished {Scenario} PO {PoNumber} ({Key}, {PurchaseId}) supplier={Supplier} status={Status}",
            spec.ScenarioId,
            poLabel,
            existing.Reference,
            purchaseId,
            supplier.SupplierName,
            existing.Status);
    }

    /// <summary>
    /// An earlier attempt already created this PO in Linnworks but did not finish it (for example the delivery
    /// call failed). Continue that PO from its current status rather than creating a second one, which would leave
    /// the first behind as an undelivered PO and spend another PO number. Returns false when the PO cannot be
    /// resumed safely; the caller then creates a replacement and the earlier PO is named in a warning.
    /// </summary>
    private async Task<bool> TryResumeAsync(
        Guid purchaseId,
        ResolvedCatalog catalog,
        PurchaseScenarioSpec spec,
        PurchaseOrderRunItem existing,
        CancellationToken cancellationToken)
    {
        PurchaseOrderResponse? po;
        try
        {
            po = await _client.GetPurchaseOrderAsync(purchaseId, cancellationToken).ConfigureAwait(false);
        }
        catch (LinnworksHttpException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not read the earlier PO {PurchaseId} for {Key}; creating a replacement.",
                purchaseId,
                existing.Reference);
            return false;
        }

        var header = po?.PurchaseOrderHeader;
        var status = header?.Status?.Trim().ToUpperInvariant();
        var savedNumber = header?.ExternalInvoiceNumber?.Trim();

        // Only adopt a PO that carries the number this run assigned. A mismatch means the create step's
        // read-back already rejected it, so it must not be counted as this scenario's PO.
        var numberMatches = !string.IsNullOrWhiteSpace(existing.PurchaseOrderNumber)
                            && string.Equals(savedNumber, existing.PurchaseOrderNumber, StringComparison.OrdinalIgnoreCase);
        if (po is not null && header is not null && numberMatches)
        {
            var poLabel = existing.PurchaseOrderNumber!;
            if ((status == "DELIVERED" && !spec.Partial) || (status == "PARTIAL" && spec.Partial))
            {
                existing.Status = spec.Partial ? "Partial" : "Delivered";
                existing.Error = null;
                _logger.LogInformation(
                    "PO {PoNumber} ({Key}) was already {Status} in Linnworks; recording it as done.",
                    poLabel,
                    existing.Reference,
                    status);
                return true;
            }

            var added = po.PurchaseOrderItem.Where(i => i.pkPurchaseItemId != Guid.Empty).ToList();
            var expected = existing.StockItemIds;
            var allLinesPresent = expected.Count > 0
                                  && added.Count == expected.Count
                                  && expected.All(id => added.Any(l => l.fkStockItemId == id));
            if (status == "OPEN" && allLinesPresent)
            {
                _logger.LogInformation(
                    "Resuming PO {PoNumber} ({Key}, {PurchaseId}) from OPEN; delivering it now.",
                    poLabel,
                    existing.Reference,
                    purchaseId);
                var lines = catalog.Items.Where(i => expected.Contains(i.StockItemId)).ToList();
                await DeliverAsync(spec, purchaseId, added, lines, existing, poLabel, cancellationToken)
                    .ConfigureAwait(false);
                existing.Error = null;
                return true;
            }
        }

        _logger.LogWarning(
            "Earlier PO {PurchaseId} for {Key} (number '{SavedNumber}', status {Status}) cannot be resumed; " +
            "creating a replacement. Delete or close the earlier PO in Linnworks.",
            purchaseId,
            existing.Reference,
            savedNumber ?? "(none)",
            status ?? "(unknown)");
        return false;
    }

    /// <summary>Takes an OPEN purchase order to its scenario's end state and records the stock it adds.</summary>
    private async Task DeliverAsync(
        PurchaseScenarioSpec spec,
        Guid purchaseId,
        IReadOnlyList<PurchaseOrderItem> added,
        IReadOnlyList<StockItem> lines,
        PurchaseOrderRunItem existing,
        string poLabel,
        CancellationToken cancellationToken)
    {
        if (spec.Partial)
        {
            var deliver = Math.Min(spec.DeliverQuantity, spec.Quantity);
            string? status = null;
            foreach (var line in added)
            {
                var delivered = await _client.DeliverPurchaseItemAsync(
                    new DeliverPurchaseItemParameter
                    {
                        pkPurchaseId = purchaseId,
                        pkPurchaseItemId = line.pkPurchaseItemId,
                        Delivered = deliver
                    },
                    cancellationToken).ConfigureAwait(false);
                status = delivered.PurchaseOrderHeader?.Status ?? status;
            }

            if (!string.Equals(status, "PARTIAL", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Partial delivery of PO {poLabel} ({existing.Reference}) left the purchase order '{status ?? "unknown"}' instead of PARTIAL.");
            }

            foreach (var stockItem in lines)
            {
                stockItem.Available += deliver;
            }

            existing.Status = "Partial";
            return;
        }

        await DeliverAllAsync(purchaseId, added, spec.Quantity, poLabel, cancellationToken)
            .ConfigureAwait(false);
        foreach (var stockItem in lines)
        {
            stockItem.Available += spec.Quantity;
        }

        existing.Status = "Delivered";
    }

    private async Task DeliverAllAsync(
        Guid purchaseId,
        IReadOnlyList<PurchaseOrderItem> lines,
        int quantity,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeliverPurchaseItemAllAsync(purchaseId, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (LinnworksHttpException ex) when (RequiresBatchDelivery(ex))
        {
            _logger.LogWarning(
                ex,
                "Deliver_PurchaseItemAll blocked by batch tracking on {Reference}; delivering lines with seed batch numbers",
                reference);
        }

        var batchNumber = $"SEED-{DateTime.UtcNow:yyyyMMddHHmmss}";
        foreach (var line in lines)
        {
            await _client.DeliverPurchaseItemAsync(
                new DeliverPurchaseItemParameter
                {
                    pkPurchaseId = purchaseId,
                    pkPurchaseItemId = line.pkPurchaseItemId,
                    Delivered = quantity,
                    BatchNumber = batchNumber,
                    BatchStatus = "AVAILABLE",
                    PrioritySequence = 0
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool RequiresBatchDelivery(LinnworksHttpException ex)
        => ex.ResponseBody.Contains("Batch", StringComparison.OrdinalIgnoreCase)
           || ex.Message.Contains("Batch", StringComparison.OrdinalIgnoreCase);

    private async Task<PurchaseOrderItem?> ResolveAddedLineAsync(
        Guid purchaseId,
        Guid stockItemId,
        CancellationToken cancellationToken)
    {
        var po = await _client.GetPurchaseOrderAsync(purchaseId, cancellationToken).ConfigureAwait(false);
        return po.PurchaseOrderItem?
            .FirstOrDefault(i => i.fkStockItemId == stockItemId && i.pkPurchaseItemId != Guid.Empty);
    }

    private async Task AddLandedCostAsync(
        Guid purchaseId,
        string reference,
        string poLabel,
        CurrencyConversionRate currency,
        CancellationToken cancellationToken)
    {
        var types = await _client.GetAdditionalCostTypesAsync(cancellationToken).ConfigureAwait(false) ?? [];
        var costType = types.FirstOrDefault(t => t.AdditionalCostTypeId > 0)
            ?? throw new InvalidOperationException(
                "PO-ADDITIONAL-COST needs at least one additional cost type in Linnworks. Configure one under Purchase Orders settings.");
        _logger.LogInformation(
            "Adding additional cost type {TypeId} {TypeName} on PO {PoNumber}",
            costType.AdditionalCostTypeId,
            costType.TypeName,
            poLabel);
        await _client.ModifyPurchaseOrderAdditionalCostAsync(
            purchaseId,
            [
                new AddAdditionalCostItem
                {
                    AdditionalCostTypeId = costType.AdditionalCostTypeId,
                    Reference = reference,
                    SubTotalLineCost = 5,
                    TaxRate = 20,
                    Currency = currency.Currency,
                    ConversionRate = currency.ConversionRate <= 0 ? 1 : currency.ConversionRate,
                    AllocationMethod = string.IsNullOrWhiteSpace(costType.AllocationMethod)
                        ? "ByValue"
                        : costType.AllocationMethod
                }
            ],
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Short PO number: "PO" + yyMMdd + 2-digit daily sequence (PO26120101, PO26120102, ...).
    /// The sequence is persisted in rotation.json and keeps counting within the same day, so a
    /// --force re-run or a retry after a failure never reuses a number already sent to Linnworks.
    /// </summary>
    private static string NextPurchaseOrderNumber(DateOnly runDate, RotationState rotation)
    {
        var day = runDate.ToString("yyyy-MM-dd");
        if (!string.Equals(rotation.PurchaseOrderSequenceDate, day, StringComparison.Ordinal))
        {
            rotation.PurchaseOrderSequenceDate = day;
            rotation.PurchaseOrderSequence = 0;
        }

        rotation.PurchaseOrderSequence++;
        return $"PO{runDate:yyMMdd}{rotation.PurchaseOrderSequence:00}";
    }

    private static bool IsComplete(PurchaseOrderRunItem item)
        => item.PurchaseId.HasValue
           && (item.Status.Equals("Delivered", StringComparison.OrdinalIgnoreCase)
               || item.Status.Equals("Partial", StringComparison.OrdinalIgnoreCase)
               || item.Status.Equals("PARTIAL", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Chooses suppliers and SKUs for the day's purchase orders. Cursors come from <see cref="RotationState"/>
    /// so successive days keep moving through the account, and anything already used by a PO in the
    /// current run is skipped while unused candidates remain, so no two POs in a day share a supplier
    /// or a SKU unless the account runs out of them.
    /// </summary>
    private sealed class PurchasePicker
    {
        private readonly IReadOnlyList<Supplier> _suppliers;
        private readonly IReadOnlyList<StockItem> _items;
        private readonly HashSet<Guid> _usedSuppliers;
        private readonly HashSet<Guid> _usedItems;

        public PurchasePicker(
            IReadOnlyList<Supplier> suppliers,
            IReadOnlyList<StockItem> items,
            IEnumerable<Guid> usedSuppliers,
            IEnumerable<Guid> usedItems)
        {
            if (suppliers.Count == 0)
            {
                throw new InvalidOperationException("No supplier is available for a purchase order.");
            }

            _suppliers = suppliers;
            _items = items;
            _usedSuppliers = usedSuppliers.ToHashSet();
            _usedItems = usedItems.ToHashSet();
        }

        /// <summary>Returns null only when a filter is given and no supplier matches it.</summary>
        public Supplier? NextSupplier(ref int cursor, Func<Supplier, bool>? filter = null)
        {
            var candidates = filter is null ? _suppliers : _suppliers.Where(filter).ToList();
            if (candidates.Count == 0)
            {
                return null;
            }

            var start = Math.Abs(cursor % candidates.Count);
            var chosen = candidates[start];
            for (var offset = 0; offset < candidates.Count; offset++)
            {
                var candidate = candidates[(start + offset) % candidates.Count];
                if (!_usedSuppliers.Contains(candidate.pkSupplierID))
                {
                    chosen = candidate;
                    cursor += offset;
                    break;
                }
            }

            cursor++;
            _usedSuppliers.Add(chosen.pkSupplierID);
            return chosen;
        }

        public List<StockItem> TakeItems(ref int cursor, int count)
        {
            if (_items.Count < count)
            {
                throw new InvalidOperationException(
                    $"This purchase order needs {count} distinct SKUs. The location has {_items.Count}.");
            }

            var start = Math.Abs(cursor % _items.Count);
            var ordered = Enumerable.Range(0, _items.Count)
                .Select(offset => _items[(start + offset) % _items.Count])
                .ToList();

            // Prefer SKUs not yet used today; fall back to reuse only when the account has too few.
            var picked = ordered.Where(i => !_usedItems.Contains(i.StockItemId)).Take(count).ToList();
            if (picked.Count < count)
            {
                picked.AddRange(ordered
                    .Where(i => picked.All(p => p.StockItemId != i.StockItemId))
                    .Take(count - picked.Count));
            }

            cursor += ordered.IndexOf(picked[^1]) + 1;
            foreach (var item in picked)
            {
                _usedItems.Add(item.StockItemId);
            }

            return picked;
        }
    }
}
