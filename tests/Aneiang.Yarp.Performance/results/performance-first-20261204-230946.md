# Aneiang.Yarp First Batch Performance Results

- Generated: 2026-12-04 23:12:02
- Runtime: 8.0.25; processors: 12
- Regular duration: 3s; soak duration: 5s

| Group | Scenario | C | RPS | P95 ms | P99 ms | Non-success % | Backend calls | Check |
|---|---|---:|---:|---:|---:|---:|---:|---|
| Aneiang full | concurrency-1 | 1 | 1,558 | 1.19 | 2.12 | 0.00 | 4674 | PASS |
| Aneiang full | concurrency-16 | 16 | 10,579 | 2.66 | 3.70 | 0.00 | 31743 | PASS |
| Aneiang full | concurrency-64 | 64 | 10,707 | 8.94 | 11.33 | 0.00 | 32137 | PASS |
| Aneiang full | concurrency-128 | 128 | 11,684 | 16.17 | 19.59 | 0.00 | 35094 | PASS |
| Aneiang full | response-1024 | 32 | 10,763 | 4.53 | 5.94 | 0.00 | 32296 | PASS |
| Aneiang full | request-1024 | 32 | 9,606 | 5.11 | 7.29 | 0.00 | 28842 | PASS |
| Aneiang full | response-65536 | 32 | 5,092 | 15.11 | 26.33 | 0.00 | 15284 | PASS |
| Aneiang full | request-65536 | 32 | 3,749 | 14.76 | 22.83 | 0.00 | 11272 | PASS |
| Aneiang full | response-1048576 | 32 | 530 | 83.74 | 128.74 | 0.00 | 1615 | PASS |
| Aneiang full | request-1048576 | 32 | 317 | 142.24 | 192.57 | 0.00 | 955 | PASS |
| log-meta | plain | 32 | 11,604 | 4.35 | 5.63 | 0.00 | 34843 | PASS |
| log-request | post-64kb | 32 | 3,494 | 15.44 | 27.57 | 0.00 | 10496 | PASS |
| log-response | response-64kb | 32 | 4,827 | 19.42 | 28.09 | 0.00 | 14488 | PASS |
| log-sqlite | post-64kb | 32 | 3,438 | 16.99 | 26.91 | 0.00 | 10361 | PASS |
| waf-normal | normal | 32 | 11,727 | 4.16 | 5.65 | 0.00 | 35192 | PASS |
| waf-attack | /api/perf/plain?q=%27%20OR%201%3D1-- | 1 | 1 | 88.57 | 88.57 | 0.00 | 1 | FAIL |
| rate-fixed | plain | 64 | 12,232 | 7.32 | 9.64 | 0.00 | 36708 | PASS |
| rate-sliding | plain | 64 | 12,085 | 7.37 | 8.92 | 0.00 | 36275 | PASS |
| rate-token | plain | 64 | 11,560 | 8.11 | 13.57 | 0.00 | 34701 | PASS |
| rate-concurrency | plain | 64 | 11,279 | 8.07 | 11.39 | 0.00 | 33863 | PASS |
| retry | /api/perf/flaky/2 | 1 | 1 | 110.73 | 110.73 | 100.00 | 1 | FAIL |
| circuit | open-half-open-closed | 1 | 7 | 0.00 | 0.00 | 0.00 | 4 | PASS |
| soak | plain-5s | 64 | 12,284 | 7.70 | 10.16 | 0.00 | 61445 | PASS |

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
