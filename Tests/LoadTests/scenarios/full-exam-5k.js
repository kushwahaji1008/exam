import { sleep } from 'k6';
import { SharedArray } from 'k6/data';
import {
  loginAndRefresh,
  startExamAndFetchQuestions,
  autosaveWithIdempotentRetry,
  navigateNext,
  submitAndVerifyZeroLostAnswers,
} from '../lib/exam-client.js';
import { openSignalRSession } from '../lib/signalr-ws.js';

const BASE_URL = (__ENV.BASE_URL || 'https://localhost').replace(/\/+$/, '');
const SCALE_PROFILE = (__ENV.SCALE_PROFILE || 'full-ramp').toLowerCase();
const DATA_PATH = __ENV.LOADTEST_DATA || '../data/seed-data.json';

const seed = new SharedArray('seed_data', function () {
  try {
    return [JSON.parse(open(DATA_PATH))];
  } catch (_) {
    // Allow static syntax parsing even before seed-loadtest.cjs generates data
    return [{
      examId: __ENV.EXAM_ID || 'EXM-LOADTEST',
      questionIds: (__ENV.QUESTION_IDS || 'q1,q2,q3,q4,q5').split(','),
      students: [{
        email: __ENV.DEMO_STUDENT_EMAIL || 'student@example.com',
        password: __ENV.DEMO_STUDENT_PASSWORD || 'Pass@12345',
      }],
    }];
  }
})[0];

function buildStages(profile) {
  if (profile === 'smoke') {
    return [
      { duration: '15s', target: 10 },
      { duration: '30s', target: 10 },
      { duration: '10s', target: 0 },
    ];
  }
  if (profile === '1k') {
    return [
      { duration: '1m', target: 1000 },
      { duration: '3m', target: 1000 },
      { duration: '30s', target: 0 },
    ];
  }
  if (profile === '3k') {
    return [
      { duration: '1m', target: 1000 },
      { duration: '2m', target: 3000 },
      { duration: '3m', target: 3000 },
      { duration: '1m', target: 0 },
    ];
  }
  // Default full production acceptance ramp: 1,000 -> 3,000 -> 5,000 concurrent students
  return [
    { duration: '2m', target: 1000 },
    { duration: '3m', target: 1000 },
    { duration: '2m', target: 3000 },
    { duration: '4m', target: 3000 },
    { duration: '3m', target: 5000 },
    { duration: '5m', target: 5000 },
    { duration: '2m', target: 0 },
  ];
}

export const options = {
  insecureSkipTLSVerify: true,
  scenarios: {
    exam_student_lifecycle: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: buildStages(SCALE_PROFILE),
      gracefulRampDown: '30s',
      exec: 'runStudentExam',
    },
    signalr_notifications_ws: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: buildStages(SCALE_PROFILE),
      gracefulRampDown: '15s',
      exec: 'runSignalRNotifications',
    },
    signalr_proctoring_ws: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: buildStages(SCALE_PROFILE),
      gracefulRampDown: '15s',
      exec: 'runSignalRProctoring',
    },
  },
  thresholds: {
    // Phase 9 Mandatory Acceptance Sign-Off SLAs
    autosave_ms: ['p(95)<80', 'p(99)<200'],
    exam_start_ms: ['p(95)<300'],
    submit_ms: ['p(95)<150'],
    http_req_failed: ['rate<0.01'],
    unhandled_5xx: ['count==0'],
    lost_answers: ['count==0'],
    duplicate_submissions: ['count==0'],
  },
};

function getStudentForVu() {
  const list = seed.students || [];
  const idx = (__VU - 1) % list.length;
  return list[idx];
}

export function runStudentExam() {
  const student = getStudentForVu();
  const simIp = `10.100.${Math.floor((__VU - 1) / 250)}.${((__VU - 1) % 250) + 1}`;
  const auth = loginAndRefresh(BASE_URL, student.email, student.password, simIp);
  if (!auth) {
    sleep(2);
    return;
  }

  const started = startExamAndFetchQuestions(BASE_URL, auth.token, seed.examId);
  if (!started) {
    sleep(2);
    return;
  }

  const qIds = started.questions.length > 0
    ? started.questions.map((q) => q.questionId || q.id).filter(Boolean)
    : (seed.questionIds || []);

  const acked = [];
  for (let i = 0; i < qIds.length; i++) {
    const qId = qIds[i];
    const reqId = `vu${__VU}-it${__ITER}-q${i}-rev1`;
    const ok = autosaveWithIdempotentRetry(
      BASE_URL,
      auth.token,
      started.attemptId,
      qId,
      'A',
      1,
      reqId,
      i === 0 // Verify offline retry replay on first question per student
    );
    if (ok) acked.push(qId);

    if (i + 1 < qIds.length) {
      navigateNext(BASE_URL, auth.token, started.attemptId, qId);
    }
    sleep(0.5);
  }

  submitAndVerifyZeroLostAnswers(BASE_URL, auth.token, started.attemptId, acked);
  sleep(1);
}

export function runSignalRNotifications() {
  const student = getStudentForVu();
  const simIp = `10.101.${Math.floor((__VU - 1) / 250)}.${((__VU - 1) % 250) + 1}`;
  const auth = loginAndRefresh(BASE_URL, student.email, student.password, simIp);
  if (!auth) {
    sleep(2);
    return;
  }

  openSignalRSession(BASE_URL, '/hubs/notifications', auth.token, 20000);
  sleep(1);
}

export function runSignalRProctoring() {
  const student = getStudentForVu();
  const simIp = `10.102.${Math.floor((__VU - 1) / 250)}.${((__VU - 1) % 250) + 1}`;
  const auth = loginAndRefresh(BASE_URL, student.email, student.password, simIp);
  if (!auth) {
    sleep(2);
    return;
  }

  openSignalRSession(BASE_URL, '/hubs/proctoring', auth.token, 20000);
  sleep(1);
}

export function handleSummary(data) {
  const metrics = data.metrics || {};
  const metricP95 = (name) => metrics[name]?.values?.['p(95)'] ?? null;
  const metricCount = (name) => metrics[name]?.values?.count ?? 0;

  const summaryReport = {
    generatedAtUtc: new Date().toISOString(),
    profile: SCALE_PROFILE,
    baseUrl: BASE_URL,
    autosaveP95Ms: metricP95('autosave_ms'),
    examStartP95Ms: metricP95('exam_start_ms'),
    submitP95Ms: metricP95('submit_ms'),
    unhandled5xx: metricCount('unhandled_5xx'),
    lostAnswers: metricCount('lost_answers'),
    duplicateSubmissions: metricCount('duplicate_submissions'),
    wsConnectErrors: metricCount('ws_connect_errors'),
  };

  return {
    'reports/latest-k6-summary.json': JSON.stringify({ ...summaryReport, raw: data }, null, 2),
  };
}
