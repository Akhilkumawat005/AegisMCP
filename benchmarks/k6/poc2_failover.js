import http from 'k6/http';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

const fallbackRescued = new Counter('aegis_fallback_rescued');

export const options = {
  scenarios: {
    open_failover_test: {
      executor: 'constant-arrival-rate',
      rate: 25,
      timeUnit: '1s',
      duration: '25s',
      preAllocatedVUs: 60,
      maxVUs: 160,
    },
  },
  thresholds: {
    dropped_iterations: ['count==0'],
    http_req_failed: ['rate<0.01'],
    aegis_fallback_rescued: ['count>0'],
  },
  summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
};

const payload = JSON.stringify({
  model: 'chat-fast',
  stream: false,
  max_tokens: 64,
  mock_delay_ms: 15,
  messages: [{ role: 'user', content: 'poc2 failover test' }],
});

const params = {
  headers: {
    'Content-Type': 'application/json',
    'X-Aegis-Virtual-Key': 'vk-bench-load-004',
    'X-Aegis-Priority': 'Tier-0',
  },
};

export default function () {
  const res = http.post(`${__ENV.GATEWAY_URL || 'http://127.0.0.1:5000'}/v1/chat/completions`, payload, params);
  if (res.headers['X-Aegis-Fallback-Triggered'] === 'true') {
    fallbackRescued.add(1);
  }
  check(res, { 'rescued with 200': (r) => r.status === 200 });
}