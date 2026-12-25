import http from 'k6/http';
import { check } from 'k6';

export const options = {
  scenarios: {
    closed_loop_bias: {
      executor: 'constant-vus',
      vus: 5,
      duration: '20s',
    },
  },
  summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
};

const payload = JSON.stringify({
  model: 'chat-fast',
  stream: false,
  max_tokens: 64,
  mock_delay_ms: 15,
  messages: [{ role: 'user', content: 'poc1 closed loop' }],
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