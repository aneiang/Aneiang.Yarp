# Aneiang.Yarp First Batch Performance Results

- Generated: 2026-12-04 23:17:26
- Runtime: 8.0.25; processors: 12
- Regular duration: 3s; soak duration: 5s

| Group | Scenario | C | RPS | P95 ms | P99 ms | Non-success % | Backend calls | Check |
|---|---|---:|---:|---:|---:|---:|---:|---|
| Aneiang full | concurrency-1 | 1 | 1,987 | 0.76 | 0.99 | 0.00 | 5962 | PASS |
| Aneiang full | concurrency-16 | 16 | 13,169 | 1.80 | 2.23 | 0.00 | 39510 | PASS |
| Aneiang full | concurrency-64 | 64 | 14,682 | 5.89 | 7.17 | 0.00 | 44063 | PASS |
| Aneiang full | concurrency-128 | 128 | 14,901 | 11.76 | 14.47 | 0.00 | 44717 | PASS |
| Aneiang full | response-1024 | 32 | 13,502 | 3.48 | 4.91 | 0.00 | 40523 | PASS |
| Aneiang full | request-1024 | 32 | 12,273 | 3.51 | 4.33 | 0.00 | 36831 | PASS |
| Aneiang full | response-65536 | 32 | 6,162 | 16.82 | 23.96 | 0.00 | 18494 | PASS |
| Aneiang full | request-65536 | 32 | 4,651 | 11.30 | 21.73 | 0.00 | 14032 | PASS |
| Aneiang full | response-1048576 | 32 | 682 | 66.69 | 75.77 | 0.00 | 2059 | PASS |
| Aneiang full | request-1048576 | 32 | 370 | 120.87 | 149.30 | 0.00 | 1132 | PASS |
| log-meta | plain | 32 | 13,756 | 3.45 | 4.33 | 0.00 | 41277 | PASS |
| log-request | post-64kb | 32 | 4,458 | 12.42 | 22.61 | 0.00 | 13389 | PASS |
| log-response | response-64kb | 32 | 6,075 | 14.23 | 23.86 | 0.00 | 18243 | PASS |
| log-sqlite | post-64kb | 32 | 4,547 | 11.43 | 25.95 | 0.00 | 13729 | PASS |
| waf-normal | normal | 32 | 13,307 | 3.46 | 5.15 | 0.00 | 39942 | PASS |
| waf-attack | /api/perf/plain?q=%27%20OR%201%3D1-- | 1 | 1 | 79.37 | 79.37 | 0.00 | 1 | FAIL |
| rate-fixed | plain | 64 | 14,334 | 6.30 | 8.03 | 0.00 | 43028 | PASS |
| rate-sliding | plain | 64 | 15,136 | 5.79 | 7.52 | 0.00 | 45435 | PASS |
| rate-token | plain | 64 | 14,299 | 6.11 | 7.83 | 0.00 | 42930 | PASS |
| rate-concurrency | plain | 64 | 14,823 | 5.65 | 6.92 | 0.00 | 44493 | PASS |
| retry | /api/perf/flaky/2 | 1 | 1 | 97.22 | 97.22 | 100.00 | 1 | FAIL |
| circuit | open-half-open-closed | 1 | 7 | 0.00 | 0.00 | 0.00 | 4 | PASS |
| soak | plain-5s | 64 | 14,023 | 6.50 | 8.98 | 0.00 | 70131 | PASS |

## Functional Assertions

- Aneiang full/concurrency-1: PASS - All responses successful; observed `load`.
- Aneiang full/concurrency-16: PASS - All responses successful; observed `load`.
- Aneiang full/concurrency-64: PASS - All responses successful; observed `load`.
- Aneiang full/concurrency-128: PASS - All responses successful; observed `load`.
- Aneiang full/response-1024: PASS - All responses successful; observed `load`.
- Aneiang full/request-1024: PASS - All responses successful; observed `load`.
- Aneiang full/response-65536: PASS - All responses successful; observed `load`.
- Aneiang full/request-65536: PASS - All responses successful; observed `load`.
- Aneiang full/response-1048576: PASS - All responses successful; observed `load`.
- Aneiang full/request-1048576: PASS - All responses successful; observed `load`.
- log-meta/plain: PASS - All responses successful; observed `load`.
- log-request/post-64kb: PASS - All responses successful; observed `load`.
- log-response/response-64kb: PASS - All responses successful; observed `load`.
- log-sqlite/post-64kb: PASS - All responses successful; observed `load`.
- waf-normal/normal: PASS - All responses successful; observed `load`.
- waf-attack//api/perf/plain?q=%27%20OR%201%3D1--: FAIL - Expected status 403, backend calls 0; observed `OK`.
- rate-fixed/plain: PASS - Expected policy rejections included; observed `load`.
- rate-sliding/plain: PASS - Expected policy rejections included; observed `load`.
- rate-token/plain: PASS - Expected policy rejections included; observed `load`.
- rate-concurrency/plain: PASS - Expected policy rejections included; observed `load`.
- retry//api/perf/flaky/2: FAIL - Expected status 200, backend calls 3; observed `ServiceUnavailable`.
- circuit/open-half-open-closed: PASS - 3 backend failures, 3 open rejections, successful half-open probe; observed `503/503/503/503/503/503/200`.
- soak/plain-5s: PASS - All responses successful; observed `load`.

> Same-machine closed-loop benchmark. Policy rejection percentages are expected for rate-limit and WAF scenarios and are not transport failures.
