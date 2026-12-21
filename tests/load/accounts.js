// Load test for the Accounts API (k6, https://k6.io).
//
//   k6 run -e BASE_URL=https://accounts.test.example.com -e ACCESS_TOKEN=<entra id token> tests/load/accounts.js
//
// Run it against a test environment, never against production. The token must belong to a caller that
// may create and read its own accounts. Thresholds make the run fail (exit code 99) when the service
// regresses: tune them to the SLO of the environment under test.
import http from 'k6/http';
import { check, group, sleep } from 'k6';
import { Rate, Trend } from 'k6/metrics';
import { uuidv4 } from 'https://jslib.k6.io/k6-utils/1.4.0/index.js';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:8080';
const ACCESS_TOKEN = __ENV.ACCESS_TOKEN || '';
const TARGET_RPS = Number(__ENV.TARGET_RPS || 50);

const createDuration = new Trend('accounts_create_duration', true);
const businessErrors = new Rate('accounts_business_errors');

export const options = {
  scenarios: {
    steady_flow: {
      executor: 'constant-arrival-rate',
      rate: TARGET_RPS,
      timeUnit: '1s',
      duration: __ENV.DURATION || '2m',
      preAllocatedVUs: 50,
      maxVUs: 200,
    },
  },
  thresholds: {
    // Latency
    http_req_duration: ['p(95)<300', 'p(99)<800'],
    'http_req_duration{name:create}': ['p(95)<400'],
    accounts_create_duration: ['p(95)<400'],
    // Errors
    http_req_failed: ['rate<0.01'],
    checks: ['rate>0.99'],
    accounts_business_errors: ['rate<0.01'],
    // Throughput: the arrival rate must actually be sustained
    http_reqs: [`rate>${TARGET_RPS}`],
    dropped_iterations: ['count<10'],
  },
};

const headers = (extra = {}) => ({
  headers: {
    Authorization: `Bearer ${ACCESS_TOKEN}`,
    'Content-Type': 'application/json',
    ...extra,
  },
});

export default function () {
  const body = JSON.stringify({
    holderName: `Load Test ${uuidv4().substring(0, 8)}`,
    email: 'load.test@example.com',
    accountType: 'SAVINGS',
    balance: 100,
  });

  let id;
  let etag;

  group('create (idempotent)', () => {
    const response = http.post(`${BASE_URL}/api/v1/accounts`, body, {
      ...headers({ 'Idempotency-Key': uuidv4() }),
      tags: { name: 'create' },
    });
    createDuration.add(response.timings.duration);
    const ok = check(response, { 'create returns 201': (r) => r.status === 201 });
    businessErrors.add(!ok);
    if (ok) {
      id = response.json('id');
      etag = response.headers.Etag;
    }
  });

  if (!id) {
    return;
  }

  group('read', () => {
    const response = http.get(`${BASE_URL}/api/v1/accounts/${id}`, { ...headers(), tags: { name: 'get' } });
    check(response, { 'get returns 200': (r) => r.status === 200, 'etag present': (r) => !!r.headers.Etag });
  });

  group('update with optimistic concurrency', () => {
    const response = http.patch(`${BASE_URL}/api/v1/accounts/${id}`, JSON.stringify({ balance: 250 }), {
      ...headers({ 'If-Match': etag }),
      tags: { name: 'patch' },
    });
    check(response, { 'patch returns 200': (r) => r.status === 200 });
  });

  group('list (keyset pagination)', () => {
    const response = http.get(`${BASE_URL}/api/v1/accounts?limit=20`, { ...headers(), tags: { name: 'list' } });
    check(response, { 'list returns 200': (r) => r.status === 200 });
  });

  sleep(0.1);
}
