# ExamPlatform 5,000-Student Production Readiness Sign-Off

> **Rule:** Never mark this sign-off as APPROVED until all criteria below are **observed passing** against a multi-node Replica Set + Redis + Nginx + API replicas environment under real `k6` 5,000-VU execution.

## Environment & Test Metadata
- **Date / UTC:** `_PENDING_LIVE_5K_RUN_`
- **Target Cluster Spec:** _CPU / RAM / Nodes_
- **Commit SHA / Image Tag:** `_PENDING_`
- **Scale Executed:** `1,000 -> 3,000 -> 5,000` concurrent VUs (`full-exam-5k.js` + `signalr-hubs-5k.js` + `chaos/*.sh`)

## Mandatory Acceptance Criteria
| Criterion | Target | Observed Status | Evidence / Report Link |
|---|---|---|---|
| Lost acknowledged exam answers (`lost_answers`) | **0** | Pending 5k live run | Concurrent invariant integration tests passed locally; await 5k `latest-k6-summary.json` |
| Duplicate wallet deductions / free purchases | **0** | Verified (Concurrent Tests) / Pending 5k | `Phase9_ConcurrentWalletDoubleSpend` + `Phase5_WalletAcid` passed |
| Duplicate final submissions / missed deadlines | **0** | Pending 5k live run | Concurrent submit integration tests passed locally; await 5k `latest-k6-summary.json` |
| Unauthorized cross-student / cross-teacher leaks | **0** | **Verified (Automated OWASP Suite)** | `Phase9OwaspSecurityTests` passed |
| Autosave SLA (`PUT /responses/{qId}`) | **p95 < 80 ms** | Pending 5k live run | `latest-k6-summary.json` -> `autosaveP95Ms` |
| Exam Start SLA (`POST /attempts`) | **p95 < 300 ms** | Pending 5k live run | `latest-k6-summary.json` -> `examStartP95Ms` |
| Exam Submit SLA (`POST /submit`) | **p95 < 150 ms** | Pending 5k live run | `latest-k6-summary.json` -> `submitP95Ms` |
| Unhandled Server Errors (`5xx`) | **0%** (normal & rolling restart) | Pending 5k live run | `unhandled_5xx == 0` |
| Chaos: Kill 1 API Container Mid-Exam | Clean failover, 0 lost ACKs | Pending cluster chaos run | `chaos-kill-api.sh` |
| Chaos: Temporary Redis Outage | Graceful local fallback, 0 `5xx` | Verified (Integration) / Pending cluster run | `Phase7_RedisOutage` + `chaos-drop-redis.sh` |
| Chaos: MongoDB Primary `rs.stepDown()` | Clean election & retry, 0 lost ACKs | Pending cluster chaos run | `chaos-mongo-stepdown.sh` |
