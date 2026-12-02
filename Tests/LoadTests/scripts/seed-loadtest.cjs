#!/usr/bin/env node
'use strict';

// Seeds an isolated load-test exam (with questions) and N virtual students via ExamPlatform APIs.
// Usage:
//   BASE_URL=https://localhost ADMIN_EMAIL=... ADMIN_PASSWORD=... STUDENT_COUNT=5000 node Tests/LoadTests/scripts/seed-loadtest.cjs

const fs = require('node:fs');
const path = require('node:path');

process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0';

const BASE_URL = (process.env.BASE_URL || 'https://localhost').replace(/\/+$/, '');
const ADMIN_EMAIL = process.env.ADMIN_EMAIL;
const ADMIN_PASSWORD = process.env.ADMIN_PASSWORD;
const STUDENT_COUNT = Math.max(1, Number(process.env.STUDENT_COUNT || 500));
const STUDENT_PASSWORD = process.env.STUDENT_PASSWORD || 'LoadTest!Pass2026';
const OUTPUT_PATH = process.env.LOADTEST_DATA || path.resolve(__dirname, '../data/seed-data.json');

if (!ADMIN_EMAIL || !ADMIN_PASSWORD) {
  console.error('ERROR: Set ADMIN_EMAIL and ADMIN_PASSWORD environment variables before seeding load-test data.');
  process.exit(1);
}

async function apiJson(route, method, body, token) {
  const headers = { 'Content-Type': 'application/json' };
  if (token) headers.Authorization = `Bearer ${token}`;

  const res = await fetch(`${BASE_URL}${route}`, {
    method,
    headers,
    body: body ? JSON.stringify(body) : undefined,
  });

  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch (_) {}
  return { status: res.status, ok: res.ok, json, text };
}

async function main() {
  console.log(`[seed-loadtest] Logging in as admin ${ADMIN_EMAIL} against ${BASE_URL}...`);
  const loginRes = await apiJson('/api/v1/auth/login', 'POST', {
    email: ADMIN_EMAIL,
    password: ADMIN_PASSWORD,
  });

  if (!loginRes.ok || !(loginRes.json?.token || loginRes.json?.accessToken)) {
    throw new Error(`Admin login failed (${loginRes.status}): ${loginRes.text}`);
  }
  const token = loginRes.json.token || loginRes.json.accessToken;

  // Create 10 published MCQ questions for the load-test exam
  const questionIds = [];
  for (let i = 1; i <= 10; i++) {
    const qRes = await apiJson('/api/v1/questions', 'POST', {
      questionText: `LoadTest Question ${i}: What is ${i} + ${i}?`,
      type: 0,
      subjectId: 'sub_loadtest',
      topicId: 'top_loadtest',
      difficultyId: 'easy',
      marks: 4.0,
      negativeMarks: 1.0,
      options: [
        { id: 'A', text: String(i * 2) },
        { id: 'B', text: String(i * 2 + 1) },
        { id: 'C', text: String(i * 2 + 2) },
        { id: 'D', text: String(i * 2 + 3) },
      ],
      correctAnswer: 'A',
    }, token);

    const qId = qRes.json?.question?.id || qRes.json?.id || qRes.json?.data?.id;
    if (!qRes.ok || !qId) {
      throw new Error(`Failed creating question ${i}: ${qRes.status} ${qRes.text}`);
    }
    await apiJson(`/api/v1/questions/${encodeURIComponent(qId)}/publish`, 'POST', null, token);
    questionIds.push(qId);
  }

  // Create, publish & activate free concurrent exam
  const examRes = await apiJson('/api/v1/exams', 'POST', {
    courseId: 'CRS-LOADTEST',
    title: `Phase 9 LoadTest Exam (${new Date().toISOString()})`,
    description: 'Automated 1k-5k load and chaos test exam',
    durationMinutes: 90,
    type: 0,
    questionIds,
    totalMarks: 40,
    passingMarks: 16,
  }, token);

  const examId = examRes.json?.exam?.examId || examRes.json?.id || examRes.json?.examId || examRes.json?.data?.id;
  if (!examRes.ok || !examId) {
    throw new Error(`Failed creating exam: ${examRes.status} ${examRes.text}`);
  }

  await apiJson(`/api/v1/exams/${encodeURIComponent(examId)}/publish`, 'POST', null, token);
  await apiJson(`/api/v1/exams/${encodeURIComponent(examId)}/activate`, 'POST', null, token);

  // Create virtual student pool in bounded batches of 20 via Admin UserController
  const runId = Date.now();
  const students = [];
  const batchSize = 20;

  for (let start = 1; start <= STUDENT_COUNT; start += batchSize) {
    const end = Math.min(STUDENT_COUNT, start + batchSize - 1);
    const tasks = [];
    for (let idx = start; idx <= end; idx++) {
      const padded = String(idx).padStart(4, '0');
      const email = `p9_stu_${runId}_${padded}@loadtest.local`;
      tasks.push(
        apiJson('/api/v1/users', 'POST', {
          email,
          password: STUDENT_PASSWORD,
          fullName: `Load Student ${padded}`,
          role: 0, // Student
          isActive: true,
          isEmailVerified: true,
        }, token).then((r) => {
          if (!r.ok) {
            throw new Error(`Failed creating student ${email}: ${r.status} ${r.text}`);
          }
          students.push({ email, password: STUDENT_PASSWORD });
        })
      );
    }
    await Promise.all(tasks);
    console.log(`[seed-loadtest] Seeded ${students.length}/${STUDENT_COUNT} students...`);
  }

  fs.mkdirSync(path.dirname(OUTPUT_PATH), { recursive: true });
  fs.writeFileSync(OUTPUT_PATH, JSON.stringify({ examId, questionIds, students }, null, 2));
  console.log(`[seed-loadtest] Wrote seed dataset to ${OUTPUT_PATH}`);
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
