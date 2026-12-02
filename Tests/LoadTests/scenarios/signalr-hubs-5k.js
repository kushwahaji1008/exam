import { sleep } from 'k6';
import { SharedArray } from 'k6/data';
import { loginAndRefresh } from '../lib/exam-client.js';
import { openSignalRSession } from '../lib/signalr-ws.js';

const BASE_URL = (__ENV.BASE_URL || 'https://localhost').replace(/\/+$/, '');
const DATA_PATH = __ENV.LOADTEST_DATA || '../data/seed-data.json';
const HOLD_MS = Number(__ENV.WS_HOLD_MS || 45000);

const seed = new SharedArray('seed_data_ws', function () {
  try {
    return [JSON.parse(open(DATA_PATH))];
  } catch (_) {
    return [{ students: [{ email: 'student@example.com', password: 'Pass@12345' }] }];
  }
})[0];

export const options = {
  insecureSkipTLSVerify: true,
  scenarios: {
    concurrent_signalr_notifications: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '1m', target: 1000 },
        { duration: '2m', target: 3000 },
        { duration: '2m', target: 5000 },
        { duration: '3m', target: 5000 },
        { duration: '1m', target: 0 },
      ],
      exec: 'connectNotifications',
    },
    concurrent_signalr_proctoring: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '1m', target: 1000 },
        { duration: '2m', target: 3000 },
        { duration: '2m', target: 5000 },
        { duration: '3m', target: 5000 },
        { duration: '1m', target: 0 },
      ],
      exec: 'connectProctoring',
    },
  },
  thresholds: {
    ws_connect_errors: ['count==0'],
    ws_handshake_ms: ['p(95)<500'],
  },
};

function loginVu(offset) {
  const list = seed.students || [];
  const s = list[(__VU - 1) % list.length];
  const simIp = `10.${110 + offset}.${Math.floor((__VU - 1) / 250)}.${((__VU - 1) % 250) + 1}`;
  return loginAndRefresh(BASE_URL, s.email, s.password, simIp);
}

export function connectNotifications() {
  const auth = loginVu(0);
  if (auth) openSignalRSession(BASE_URL, '/hubs/notifications', auth.token, HOLD_MS);
  sleep(1);
}

export function connectProctoring() {
  const auth = loginVu(1);
  if (auth) openSignalRSession(BASE_URL, '/hubs/proctoring', auth.token, HOLD_MS);
  sleep(1);
}
