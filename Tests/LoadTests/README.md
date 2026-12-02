# ExamPlatform Phase 9 Load & Chaos Test Suite (`k6`)

Repeatable `k6` load & chaos engineering suite targeting **1,000 -> 3,000 -> 5,000** concurrent examination students.

## Structure
- `lib/exam-client.js` — Exact REST flows (`POST /api/v1/auth/login`, `/refresh-token`, `POST /api/v1/attempts`, `GET /api/v1/attempts/{id}/questions`, `PUT /api/v1/attempts/{id}/responses/{qId}` with revisions & idempotent retry replay, `/next`, `POST /api/v1/attempts/{id}/submit`, answer persistence verification).
- `lib/signalr-ws.js` — WebSocket SignalR JSON handshake (`\u001e`) & keepalive ping/pong for `/hubs/notifications` and `/hubs/proctoring`.
- `scenarios/full-exam-5k.js` — Full 5-part student workflow ramping **1,000 -> 3,000 -> 5,000 VUs** (`SCALE_PROFILE=smoke|1k|3k|full-ramp`), enforcing strict Phase 9 SLA thresholds.
- `scenarios/signalr-hubs-5k.js` — Dedicated 5,000-student dual-hub WebSocket stress test.
- `chaos/` — Sustained exam load (`chaos-exam-5k.js`) paired with automated fault injection scripts (`chaos-kill-api.sh`, `chaos-drop-redis.sh`, `chaos-mongo-stepdown.sh`).
- `scripts/seed-loadtest.cjs` — Seeds exam + published questions + virtual student accounts cleanly into `data/seed-data.json`.

## Execution Guide (Docker / Staging VPS)
1. Boot stack with load-test compose override:
   ```bash
   docker compose --env-file docker/.env -f docker/docker-compose.yml -f docker/docker-compose.k6.yml up -d --wait
   ```
2. Seed virtual exam + student dataset:
   ```bash
   BASE_URL=https://localhost ADMIN_EMAIL=admin@example.com ADMIN_PASSWORD='...' STUDENT_COUNT=5000 \
     node Tests/LoadTests/scripts/seed-loadtest.cjs
   ```
3. Run full 1k -> 3k -> 5k ramp + chaos scenarios:
   ```bash
   bash Tests/LoadTests/run-phase9-suite.sh
   ```
4. Inspect generated `Tests/LoadTests/reports/latest-k6-summary.json` and fill out `PRODUCTION_READINESS_SIGNOFF_TEMPLATE.md` **only after observing passing SLA thresholds**.
