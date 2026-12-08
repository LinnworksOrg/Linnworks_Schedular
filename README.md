# Linnworks Daily Seed

Seeds Linnworks test data every day using the scenario mix from `Linnworks_Seed_Scenarios_Catalog.xlsx`.

Shared logic lives in `LinnworksDailySeed.Core`. Two hosts call it:

| Host | Use |
|---|---|
| `LinnworksDailySeed` | Local / Windows Service (`dotnet run -- --once`) |
| `LinnworksDailySeed.Functions` | Azure Functions timer (09:00–12:00 IST) |

See [PLAN.md](PLAN.md) for the original Windows Service notes.

## Local one-shot (file run log)

```powershell
cd LinnworksDailySeed
# Fill appsettings.Local.json first
dotnet run -- --once
```

## Azure Function (blob run log)

The Function is named **`DailySeed`** (timer trigger, `LinnworksDailySeed.Functions/DailySeedFunction.cs`). It runs on
`SeedSchedule`, default `0 30 3-6 * * *` = 09:00, 10:00, 11:00 and 12:00 IST. The cron is evaluated in **UTC**. A completed
day is skipped; a failed day resumes from the blob run log in container `seed-runs` on the next fire.

Use either this Function or the local console host on a given IST day, not both: they keep separate run logs and
`rotation.json`, so running both seeds the account twice and repeats PO numbers.

### Run locally

1. Copy `LinnworksDailySeed.Functions/local.settings.json.example` to `local.settings.json` and set
   `Linnworks__ApplicationId`, `Linnworks__ApplicationSecret` and `Linnworks__PermanentToken` (the same three GUIDs as
   `appsettings.Local.json`).
2. Start Azurite, or set `AzureWebJobsStorage` to a real storage connection string.
3. Run:

```powershell
cd LinnworksDailySeed.Functions
func start
```

### Deploy

Prerequisites: Azure CLI (`az login`), Azure Functions Core Tools v4, and the .NET SDK the projects target.

1. Create the infrastructure (Flex Consumption plan, storage, `seed-runs` container, Application Insights). The three
   Linnworks values are required secure parameters; the deployment fails if any is missing. Either pass them directly:

```powershell
az group create -n rg-lwseed -l eastus
az deployment group create -g rg-lwseed -n lwseed -f infra/main.bicep `
  --parameters linnworksApplicationId=<guid> linnworksApplicationSecret=<guid> linnworksPermanentToken=<guid>
```

   or set them as environment variables and use the parameter file:

```powershell
$env:LINNWORKS_APPLICATION_ID = '<guid>'
$env:LINNWORKS_APPLICATION_SECRET = '<guid>'
$env:LINNWORKS_PERMANENT_TOKEN = '<guid>'
az deployment group create -g rg-lwseed -n lwseed -p infra/main.bicepparam
```

2. Publish the code to the app name the deployment outputs:

```powershell
$app = az deployment group show -g rg-lwseed -n lwseed --query properties.outputs.functionAppName.value -o tsv
cd LinnworksDailySeed.Functions
func azure functionapp publish $app
```

3. Check it: the Function App's **Functions** blade should list `DailySeed`. Its first run writes
   `seed-runs/yyyy-MM-dd.json` in the storage account; `Status` there is the real result (see CLAUDE.md on exit codes).

### App settings the Function needs

| Setting | Value |
|---|---|
| `AzureWebJobsStorage` | Storage **connection string** (the run log is built from it; identity-based `__accountName` is not enough) |
| `SeedSchedule` | NCRONTAB in UTC, e.g. `0 30 3-6 * * *` |
| `Linnworks__ApplicationId` / `Linnworks__ApplicationSecret` / `Linnworks__PermanentToken` | Linnworks System Integration GUIDs |
| `Seed__LocationName`, `Seed__Source` (optional) | Override `appsettings.json` |

`infra/main.bicep` sets all of these. If you create the app in the portal instead, pick **Flex Consumption**, runtime
**.NET isolated**, and add the settings above by hand. On Flex Consumption do **not** add `FUNCTIONS_EXTENSION_VERSION`,
`FUNCTIONS_WORKER_RUNTIME`, `WEBSITE_TIME_ZONE` or `TZ`: the runtime comes from the app's runtime configuration and
Linux timers run in UTC. On a classic Consumption plan, lower `functionTimeout` in `host.json` to `00:10:00`, the most
that plan allows.
