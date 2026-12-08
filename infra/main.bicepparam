using 'main.bicep'

param location = 'eastus'
param namePrefix = 'lwseed'
param seedSchedule = '0 30 3-6 * * *'
// Secrets are never committed. Set these environment variables before deploying with this file:
//   $env:LINNWORKS_APPLICATION_ID, $env:LINNWORKS_APPLICATION_SECRET, $env:LINNWORKS_PERMANENT_TOKEN
// A missing variable becomes '' and the deployment is rejected by @minLength in main.bicep.
param linnworksApplicationId = readEnvironmentVariable('LINNWORKS_APPLICATION_ID', '')
param linnworksApplicationSecret = readEnvironmentVariable('LINNWORKS_APPLICATION_SECRET', '')
param linnworksPermanentToken = readEnvironmentVariable('LINNWORKS_PERMANENT_TOKEN', '')
