import http from 'k6/http';
import { check } from 'k6';
import { Counter, Trend } from 'k6/metrics';

export const authLoginDuration = new Trend('auth_login_ms', true);
export const tokenRefreshDuration = new Trend('token_refresh_ms', true);
export const examStartDuration = new Trend('exam_start_ms', true);
export const questionsFetchDuration = new Trend('questions_fetch_ms', true);
export const autosaveDuration = new Trend('autosave_ms', true);
export const navigateDuration = new Trend('navigate_ms', true);
export const submitDuration = new Trend('submit_ms', true);

export const lostAnswersCounter = new Counter('lost_answers');
export const duplicateSubmissionsCounter = new Counter('duplicate_submissions');
export const unhandled5xxCounter = new Counter('unhandled_5xx');
export const unexpectedErrorCounter = new Counter('unexpected_errors');

function recordServerStatus(res, endpointTag) {
  if (res.status >= 500) {
    unhandled5xxCounter.add(1, { endpoint: endpointTag, status: String(res.status) });
  }
}

export function authHeaders(token) {
  return {
    Authorization: `Bearer ${token}`,
    'Content-Type': 'application/json',
  };
}

export function loginAndRefresh(baseUrl, email, password, clientIp) {
  const headers = { 'Content-Type': 'application/json' };
  if (clientIp) headers['X-Forwarded-For'] = clientIp;

  const loginRes = http.post(
    `${baseUrl}/api/v1/auth/login`,
    JSON.stringify({ email, password }),
    { headers, tags: { endpoint: 'auth_login' } }
  );
  recordServerStatus(loginRes, 'auth_login');
  authLoginDuration.add(loginRes.timings.duration);

  const okLogin = check(loginRes, {
    'login HTTP 200': (r) => r.status === 200,
    'login returns token': (r) => {
      try { return Boolean(r.json('token') || r.json('accessToken')); } catch (_) { return false; }
    },
  });
  if (!okLogin) {
    unexpectedErrorCounter.add(1, { endpoint: 'auth_login' });
    return null;
  }

  const loginBody = loginRes.json();
  const token = loginBody.token || loginBody.accessToken;
  const refreshTok = loginBody.refreshToken;

  if (refreshTok) {
    const refRes = http.post(
      `${baseUrl}/api/v1/auth/refresh-token`,
      JSON.stringify({ token, refreshToken: refreshTok }),
      { headers, tags: { endpoint: 'token_refresh' } }
    );
    recordServerStatus(refRes, 'token_refresh');
    tokenRefreshDuration.add(refRes.timings.duration);
    if (refRes.status === 200) {
      const refBody = refRes.json();
      return {
        token: refBody.token || refBody.accessToken || token,
        refreshToken: refBody.refreshToken || refreshTok,
      };
    }
  }

  return { token, refreshToken: refreshTok };
}

export function startExamAndFetchQuestions(baseUrl, token, examId) {
  const hdrs = authHeaders(token);

  const startRes = http.post(
    `${baseUrl}/api/v1/attempts`,
    JSON.stringify({ examId }),
    { headers: hdrs, tags: { endpoint: 'exam_start' } }
  );
  recordServerStatus(startRes, 'exam_start');
  examStartDuration.add(startRes.timings.duration);

  const okStart = check(startRes, {
    'start attempt 200': (r) => r.status === 200,
    'attempt has serverUtcNow and expiresAt': (r) => {
      try {
        const b = r.json();
        return Boolean(b.serverUtcNow && b.expiresAt && (b.attempt?.id || b.id));
      } catch (_) {
        return false;
      }
    },
  });

  if (!okStart) {
    unexpectedErrorCounter.add(1, { endpoint: 'exam_start' });
    return null;
  }

  const body = startRes.json();
  const attemptId = body.attempt?.id || body.id;

  const qRes = http.get(
    `${baseUrl}/api/v1/attempts/${encodeURIComponent(attemptId)}/questions`,
    { headers: hdrs, tags: { endpoint: 'questions_fetch' } }
  );
  recordServerStatus(qRes, 'questions_fetch');
  questionsFetchDuration.add(qRes.timings.duration);

  let questions = [];
  const okQs = check(qRes, {
    'attempt questions 200': (r) => r.status === 200,
    'attempt questions sanitized (no correctAnswer)': (r) => !r.body.includes('"correctAnswer"'),
  });
  if (okQs) {
    try {
      const qJson = qRes.json();
      questions = Array.isArray(qJson) ? qJson : (qJson.questions || []);
    } catch (_) {
      questions = [];
    }
  }

  return { attemptId, questions };
}

export function autosaveWithIdempotentRetry(baseUrl, token, attemptId, questionId, selectedOption, revision, clientRequestId, verifyReplay) {
  const hdrs = authHeaders(token);
  const url = `${baseUrl}/api/v1/attempts/${encodeURIComponent(attemptId)}/responses/${encodeURIComponent(questionId)}`;
  const payload = JSON.stringify({
    selectedOption,
    selectedOptions: [selectedOption],
    revision,
    clientRequestId,
  });

  const res = http.put(url, payload, { headers: hdrs, tags: { endpoint: 'autosave' } });
  recordServerStatus(res, 'autosave');
  autosaveDuration.add(res.timings.duration);

  const okSave = check(res, {
    'autosave 200 OK': (r) => r.status === 200,
    'autosave acknowledged revision': (r) => {
      try { return r.json('success') === true && Number(r.json('revision')) >= revision; } catch (_) { return false; }
    },
  });

  if (!okSave) {
    lostAnswersCounter.add(1, { stage: 'initial_save' });
    return false;
  }

  if (verifyReplay) {
    // Offline reconnect / retry replay with identical ClientRequestId must be idempotent
    const replayRes = http.put(url, payload, { headers: hdrs, tags: { endpoint: 'autosave_replay' } });
    recordServerStatus(replayRes, 'autosave_replay');
    const okReplay = check(replayRes, {
      'autosave replay 200': (r) => r.status === 200,
      'autosave replay marked IdempotentReplay': (r) => {
        try { return r.json('idempotentReplay') === true; } catch (_) { return false; }
      },
    });
    if (!okReplay) {
      lostAnswersCounter.add(1, { stage: 'idempotent_replay' });
      return false;
    }
  }

  return true;
}

export function navigateNext(baseUrl, token, attemptId, questionId) {
  const hdrs = authHeaders(token);
  const res = http.post(
    `${baseUrl}/api/v1/attempts/${encodeURIComponent(attemptId)}/questions/${encodeURIComponent(questionId)}/next`,
    null,
    { headers: hdrs, tags: { endpoint: 'navigate' } }
  );
  recordServerStatus(res, 'navigate');
  navigateDuration.add(res.timings.duration);
  return res.status === 200;
}

export function submitAndVerifyZeroLostAnswers(baseUrl, token, attemptId, acknowledgedQuestionIds) {
  const hdrs = authHeaders(token);
  const submitUrl = `${baseUrl}/api/v1/attempts/${encodeURIComponent(attemptId)}/submit`;

  const subRes = http.post(submitUrl, null, { headers: hdrs, tags: { endpoint: 'submit' } });
  recordServerStatus(subRes, 'submit');
  submitDuration.add(subRes.timings.duration);

  const okSub = check(subRes, {
    'submit 200': (r) => r.status === 200,
  });
  if (!okSub) {
    unexpectedErrorCounter.add(1, { endpoint: 'submit' });
    return false;
  }

  // Duplicate concurrent/retry submission must be idempotent (never double-grade or 500)
  const dupRes = http.post(submitUrl, null, { headers: hdrs, tags: { endpoint: 'submit_replay' } });
  recordServerStatus(dupRes, 'submit_replay');
  if (dupRes.status >= 500 || (dupRes.status !== 200 && dupRes.status !== 409 && dupRes.status !== 400)) {
    duplicateSubmissionsCounter.add(1);
  }

  // Read back persisted attempt answers and assert 0 acknowledged answers were lost
  const attRes = http.get(
    `${baseUrl}/api/v1/attempts/${encodeURIComponent(attemptId)}`,
    { headers: hdrs, tags: { endpoint: 'verify_attempt' } }
  );
  recordServerStatus(attRes, 'verify_attempt');
  if (attRes.status === 200) {
    try {
      const att = attRes.json();
      const persisted = Array.isArray(att.answers) ? att.answers : [];
      const persistedMap = new Set(persisted.map((a) => a.questionId));
      for (const qId of acknowledgedQuestionIds) {
        if (!persistedMap.has(qId)) {
          lostAnswersCounter.add(1, { stage: 'post_submit_verify' });
        }
      }
    } catch (_) {
      lostAnswersCounter.add(1, { stage: 'post_submit_parse' });
    }
  }

  return true;
}
