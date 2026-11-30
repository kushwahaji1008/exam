# ExamPlatform Backup, Restore & Rolling Deployment Runbook

## 1. Automated MongoDB Replica Set PITR Backups
Backups run via [`scripts/backup-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/backup-mongo.sh) targeting `readPreference=secondaryPreferred` with `--oplog --gzip` so backups capture a consistent point-in-time snapshot without placing heavy read load on the Primary node.

### Daily Cron Example (VPS Host)
```cron
0 2 * * * cd /opt/examplatform/backend && MONGO_ROOT_USER=examadmin MONGO_ROOT_PASSWORD=... S3_BUCKET=s3://examplatform-backups/mongo ./scripts/backup-mongo.sh >> /var/log/examplatform-backup.log 2>&1
```

## 2. Backup Restore Procedure (Tested Runbook)
Restore via [`scripts/restore-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/restore-mongo.sh):
1. Verify integrity checksum cleanly before mutating any data (`sha256sum -c <archive>.sha256`).
2. Pause write traffic if performing full rollback:
   `docker compose -f docker/docker-compose.yml stop worker api-1 api-2`
3. Execute oplog-consistent restore:
   `MONGO_ROOT_USER=examadmin MONGO_ROOT_PASSWORD=... ./scripts/restore-mongo.sh ./backups/mongo/<archive>.archive.gz --yes`
4. Restart application tiers and run smoke checks:
   `docker compose -f docker/docker-compose.yml up -d worker api-1 api-2 && ./scripts/smoke-test.sh`

## 3. Zero-Downtime Rolling API Deployment
Executed via [`scripts/rolling-deploy.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/rolling-deploy.sh):
1. `worker` restarts first; active outbox leases (`LockedUntilUtc`) automatically recover or cleanly release back to `Pending`.
2. `api-1` recreates while Nginx continues serving REST & SignalR hubs via healthy `api-2`.
3. Once `api-1` passes `/health/ready` (MongoDB ping + indexes initialized), `api-2` recreates; connected SignalR clients reconnect via Redis backplane (`ip_hash` failover + `withAutomaticReconnect`).
4. Post-deploy verification via [`scripts/smoke-test.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/smoke-test.sh).
