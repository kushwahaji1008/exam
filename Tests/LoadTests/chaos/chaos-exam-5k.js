import { sleep } from 'k6';
import { SharedArray } from 'k6/data';
import {
  loginAndRefresh,
  startExamAndFetchQuestions,
  autosaveWithIdempotentRetry,
  submitAndVerifyZeroLostAnswers,
} from '../lib/exam-client.js';

const BASE_URL = (__ENV.BASE_URL || 'https://localhost').replace(/\/+$/, '');
const DATA_PATH = __ENV.LOADTEST_DATA || '../data/seed-data.json';
const VUS = Number(__ENV.CHAOS_VUS || 1000);

const seed = new SharedArray('seed_data_chaos', function () {
  try {
    return [JSON.parse(open(DATA_PATH))];
  } catch (_) {
    return [{
      examId: 'EXM-LOADTEST',
      questionIds: ['q1', 'q2', 'q3'],
      students: [{ email: 'student@example.com', password: 'Pass@12345' }],
    }];
  }
})[0];

// Sustained steady load executed concurrently while external chaos fault scripts run:
// - chaos-kill-api.sh (kills api-1 mid-exam)
// - chaos-drop-redis.sh (pauses/drops Redis briefly)
// - chaos-mongo-stepdown.sh (triggers MongoDB rs.stepDown())
export const options = {
  insecureSkipTLSVerify: true,
  scenarios: {
    sustained_chaos_exam: {
      executor: 'constant-vus',
      vus: VUS,
      duration: __ENV.CHAOS_DURATION || '3m',
    },
  },
  thresholds: {
    autosave_ms: ['p(95)<150'],
    lost_answers: ['count==0'],
    duplicate_submissions: ['count==0'],
    unhandled_5xx: ['count==0'],
  },
};

export default function () {
  const list = seed.students || [];
  const s = list[(__VU - 1) % list.length];
  const simIp = `10.120.${Math.floor((__VU - 1) / 250)}.${((__VU - 1) % 250) + 1}`;
  const auth = loginAndRefresh(BASE_URL, s.email, s.password, simIp);
  if (!auth) {
    sleep(1);
    return;
  }

  const started = startExamAndFetchQuestions(BASE_URL, auth.token, seed.examId);
  if (!started) {
    sleep(1);
    return;
  }

  const qIds = started.questions.length > 0
    ? started.questions.map((q) => q.questionId || q.id).filter(Boolean)
    : (seed.questionIds || []);

  const acked = [];
  for (let round = 1; round <= 3; round++) {
    for (let i = 0; i < qIds.length; i++) {
      const qId = qIds[i];
      const reqId = `chaos-vu${__VU}-it${__ITER}-q${i}-r${round}`;
      const ok = autosaveWithIdempotentRetry(
        BASE_URL,
        auth.token,
        started.attemptId,
        qId,
        round % 2 === 0 ? 'B' : 'A',
        round,
        reqId,
        round === 1 && i === 0
      );
      if (ok && round === 1) acked.push(qId);
      sleep(0.5);
    }
  }

  submitAndVerifyZeroLostAnswers(BASE_URL, auth.token, started.attemptId, acked);
  sleep(1);
}
