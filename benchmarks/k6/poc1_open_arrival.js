import http from 'k6/http';
import { check } from 'k6';

export const options = {
  scenarios: {
    open_arrival_honest: {
      executor: 'constant-arrival-rate',
      rate: 40,
      timeUnit: '1s',
      duration: '20s',
      preAllocatedVUs: 50,
      maxVUs: 120,
    },
  },
  thresholds: {
    dropped_iterations: ['count==0'],
    http_req_failed: ['rate<0.01'],
  },
  summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
};

const payload = JSON.stringify({
  model: 'chat-fast',
  stream: false,
  max_tokens: 64,
  mock_delay_ms: 15,
  messages: [{ role: 'user', content: 'poc1 open arrival' }],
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
  check(res, { 'status 200': (r) => r.status === 200 });
}