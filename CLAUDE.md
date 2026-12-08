# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A data seeder, not a product. Every day it writes a fixed mix of test data (purchase orders, orders, cancels, refunds, returns) into a **real Linnworks account** over the public Linnworks API, so that SyncTools has fresh data to download. There is no local database and no mock layer: running the seed calls the live account named by the configured credentials.

Target framework is `net10.0` across all three projects; the Flex Consumption runtime in `infra/main.bicep` is `dotnet-isolated` 10.0 to match. There is no test project.

## Build and run

```powershell
dotnet build Linnworks_Schedular.slnx

# Console / Windows Service host — one-shot, writes run log to ./runs/
cd LinnworksDailySeed
dotnet run -- --once            # skips the day if already Completed
dotnet run -- --force           # archives the existing run log and re-seeds with a new prefix
dotnet run                      # long-running: sleeps until Seed:RunAt in Seed:TimeZone

# Azure Functions host — timer trigger, run log in blob container `seed-runs`
cd LinnworksDailySeed.Functions
func start                      # needs Azure Functions Core Tools + Azurite (or a real AzureWebJobsStorage)
```

Before the first run, copy the gitignored secrets files from their examples:
`LinnworksDailySeed/appsettings.Local.json.example` → `appsettings.Local.json`, and
`LinnworksDailySeed.Functions/local.settings.json.example` → `local.settings.json`.
`AuthClient` rejects anything that is not three valid GUIDs.

Deployment (Flex Consumption) is `infra/main.bicep` + `main.bicepparam`; secrets are passed as deploy-time parameters (or env vars read by the `.bicepparam`), never committed. See README.md for the `az`/`func azure functionapp publish` sequence. On Flex Consumption do not add `FUNCTIONS_EXTENSION_VERSION`, `FUNCTIONS_WORKER_RUNTIME`, `WEBSITE_TIME_ZONE` or `TZ` app settings: the runtime comes from `functionAppConfig.runtime`, and timers on Linux Flex always evaluate the cron in UTC (which `SeedSchedule` already assumes). `AzureWebJobsStorage` must be a full connection string, because `BlobRunLogStore` is built from it.

The console host and the Function keep separate run logs and separate `rotation.json`, so running both on the same IST day seeds the account twice and repeats PO numbers. Use one or the other per day.

## Architecture

`LinnworksDailySeed.Core` holds all logic and is referenced by two thin hosts. Both hosts do the same three things: pick a run-log store, call `AddLinnworksDailySeed(configuration)`, and invoke `DailyRun.ExecuteAsync(date, ct, force)`.

| Host | Run log | Trigger |
|---|---|---|
| `LinnworksDailySeed` (Worker SDK, `AddWindowsService`) | `FileRunLogStore` → `<output dir>/runs/yyyy-MM-dd.json` | `DailySeedWorker` sleeps to `Seed:RunAt` in `Seed:TimeZone`, or `--once` |
| `LinnworksDailySeed.Functions` (isolated worker) | `BlobRunLogStore` → container `seed-runs` | `DailySeedFunction` on `%SeedSchedule%`, default `0 30 3-6 * * *` = 09:00–12:00 IST |

`ServiceCollectionExtensions.AddLinnworksDailySeed` registers everything as singletons; the caller must register `IRunLogStore` first (`AddFileRunLogStore()` or `AddBlobRunLogStore(connectionString)`). Note that all projects share the `LinnworksDailySeed` root namespace regardless of assembly, so Core types are `LinnworksDailySeed.Workflows`, `.Catalog`, etc.

### Pipeline

`DailyRun` is the only orchestrator, and the order is load-bearing — refunds, cancels and returns all operate on orders created earlier in the same run:

1. `AccountCatalog.ResolveAsync` → `ResolvedCatalog`
2. `PurchaseOrderWorkflow` → `OrderWorkflow` → `CancelWorkflow` → `RefundWorkflow` → `ReturnWorkflow`
3. `DescribeFailures` recounts the run log against `DailyScenarioPlan`; any shortfall throws, so the day is marked `Failed` even when individual API calls succeeded.

`_runLogStore.Save(run)` is called after every stage. That persistence *is* the resume mechanism.

`RunLogDirectory` is resolved against `AppContext.BaseDirectory`, not the project folder, so a `dotnet run` writes to `LinnworksDailySeed/bin/Debug/net10.0/runs/` — look there, not next to the .csproj. Changing `TargetFramework` moves this folder, so copy `runs/` (including `rotation.json`) across or the rotation cursors restart.

**The exit code lies.** `DailySeedWorker` sets `Environment.ExitCode = 1` on failure, but a failed `dotnet run -- --once` has still been observed exiting 0. Do not trust the exit status in a script or cron wrapper; check `Status` in the run-log JSON, or grep the log for `One-shot seed run failed`.

### Idempotence and resume

There is no transaction and no cleanup. Re-entrancy comes entirely from stable Linnworks references plus the run log:

- Every artefact gets reference `{ReferencePrefix}-{ScenarioId}-{NN}`, where `ReferencePrefix` is `AUTO-yyyyMMdd` (or `AUTO-yyyyMMdd-F{HHmmss}` under `--force`). **Purchase orders are the exception on the Linnworks side:** the reference is only the run-log key. Linnworks does not number API-created POs, so the seeder sends its own short number as `ExternalInvoiceNumber` (`PO` + `yyMMdd` + a 2-digit daily sequence kept in `rotation.json`, e.g. `PO26120101`), reads it back via `Get_PurchaseOrder`, fails the PO if it was not saved, and stores it as `PurchaseOrderNumber` on the run-log item. `SupplierReferenceNumber` is sent blank.
- A PO that an earlier attempt created but did not finish is resumed from its Linnworks status (`OPEN` → deliver; already `DELIVERED`/`PARTIAL` → record as done) instead of being created again. Only when it cannot be resumed is a replacement created, and the earlier PO is named in a warning for manual clean-up.
- PO suppliers and SKUs are walked in GUID order (not name/SKU order) by `PurchaseOrderWorkflow.PurchasePicker`, which skips any supplier or SKU already used by a PO earlier in the same run while unused ones remain.
- Each workflow looks up its run-log item by that reference and **skips anything already complete** (`OrderId` set, PO `Delivered`/`Partial`, refund `Actioned`, return `Booked`).
- `Status == "Completed"` means the whole day is skipped. `Status == "Failed"` is cleared back to `InProgress` so the next timer fire resumes mid-day against the same references.
- `--force` archives the old log to `*.bak.json` and starts a fresh prefix, which creates a *second* set of records in Linnworks. It does not undo the first.
- `RotationState` (`rotation.json`, next to the run logs) persists customer/SKU/supplier cursors **across days** so successive runs do not keep reusing the same first customer and SKU.

### Scenario matrix

`Scenarios/DailyScenarioPlan.cs` is the single source of truth for what gets created — static lists of `PurchaseScenarioSpec` / `OrderScenarioSpec` / `RefundScenarioSpec` / `ReturnScenarioSpec` derived from `Linnworks_Seed_Scenarios_Catalog.xlsx`. To change volumes or add a scenario, edit this file; the `Seed:*Count` settings in appsettings are documentation only and change nothing. Refund and return specs name a `SourceScenarioId`, so they require enough *processed* orders of that scenario to exist — changing an order spec's `Count` or `Process` flag can break a downstream refund spec. Secondary scenarios folded into an existing write are recorded as free text on `AlsoCovers` rather than created separately.

### Linnworks API access

`AuthClient` exchanges ApplicationId/Secret/PermanentToken at `Auth/AuthorizeByApplication` for a `(Token, Server)` pair, cached 15 minutes behind a `SemaphoreSlim`. `LinnworksClient` is the only caller: it builds the per-account URL from the returned `Server`, and `SendWithAuthRetryAsync` re-authorizes once and retries on 401/403, and waits out a 429 (Retry-After, max 60 s) up to 3 times. Nothing else is retried: a 5xx or dropped connection may already have applied a write, so a retry could duplicate an order or PO. Failures throw `LinnworksHttpException` carrying the endpoint and raw response body.

The API is inconsistent, and the client mirrors that rather than normalizing it: some endpoints are `application/x-www-form-urlencoded` with a **JSON-serialized value inside a form field** (`createParameters=`, `addItemParameter=`), others take plain JSON bodies, others are GETs with query strings. When adding an endpoint, copy the shape of the neighbouring method for that controller instead of guessing. `WriteJsonOptions` deliberately uses `PropertyNamingPolicy = null` because Linnworks expects the exact casing of the model property names.

Known API quirks already encoded in the workflows — preserve them:

- Orders are created in chunks of 20 via `CreateOrders`.
- A blank subsource is rejected on create, so one is always supplied and then cleared afterwards for the scenarios that want it empty.
- `Deliver_PurchaseItemAll` fails on batch-tracked items; `PurchaseOrderWorkflow` falls back to per-line delivery with a seed batch number.
- Never sum stock across locations — fulfilment-centre locations mirror availability. `AccountCatalog` filters to non-fulfilment locations for this reason.

### Catalog resolution

`AccountCatalog` only ever *reads* reference data: it picks a non-fulfilment location (`Seed:LocationName`, else `Default`, else the first), and builds pools of suppliers, payment methods, postal services, stock items, composites, existing customers, subsources and currency rates. It never creates a placeholder supplier, SKU or customer — if the account has no usable stock items or no customers it throws, and that is intended. `ResolvedCatalog.Pick*(slot)` methods are the only way workflows choose reference data; they round-robin by slot so a run spreads across the account.
