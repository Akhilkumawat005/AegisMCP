import http from 'k6/http';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

const tier2ShedCount = new Counter('aegis_tier2_shed_429');

export const options = {
  scenarios: {
    tier0_critical: {
      executor: 'constant-arrival-rate',
      exec: 'runTier0',
      rate: 15,
      timeUnit: '1s',
      duration: '20s',
      preAllocatedVUs: 20,
      maxVUs: 60,
    },
    tier2_runaway_burst: {
      executor: 'constant-arrival-rate',
      exec: 'runTier2',
      startTime: '3s',
      rate: 120,
      timeUnit: '1s',
      duration: '12s',
      preAllocatedVUs: 120,
      maxVUs: 200,
    },
  },
  thresholds: {
    dropped_iterations: ['count==0'],
    'http_req_failed{tier:tier0}': ['rate<0.005'],
    'http_req_duration{tier:tier0}': ['p(99)<250'],
    aegis_tier2_shed_429: ['count>0'],
  },
  summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
};

const baseUrl = __ENV.GATEWAY_URL || 'http://127.0.0.1:5000';

export function runTier0() {
  const payload = JSON.stringify({
    model: 'chat-fast',
    stream: false,
    max_tokens: 64,
    mock_delay_ms: 15,
    messages: [{ role: 'user', content: 'critical interactive user' }],
  });
  const res = http.post(`${baseUrl}/v1/chat/completions`, payload, {
    headers: {
      'Content-Type': 'application/json',
      'X-Aegis-Virtual-Key': 'vk-bench-load-004',
      'X-Aegis-Priority': 'Tier-0',
    },
    tags: { tier: 'tier0' },
  });
  check(res, { 'Tier-0 HTTP 200': (r) => r.status === 200 });
}

export function runTier2() {
  const payload = JSON.stringify({
    model: 'chat-fast',
    stream: false,
    max_tokens: 64,
    mock_delay_ms: 800,
    messages: [{ role: 'user', content: 'runaway background agent loop' }],
  });
  const res = http.post(`${baseUrl}/v1/chat/completions`, payload, {
    headers: {
      'Content-Type': 'application/json',
      'X-Aegis-Virtual-Key': 'vk-bench-load-004',
      'X-Aegis-Priority': 'Tier-2',
    },
    tags: { tier: 'tier2' },
  });
  if (res.status === 429) {
    tier2ShedCount.add(1);
  }
}