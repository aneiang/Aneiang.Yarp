# Aneiang.Yarp First Batch Performance Results

- Generated: 2026-12-04 23:02:50
- Runtime: 8.0.25; processors: 12
- Regular duration: 3s; soak duration: 5s

| Group | Scenario | C | RPS | P95 ms | P99 ms | Non-success % | Backend calls | Check |
|---|---|---:|---:|---:|---:|---:|---:|---|
| Aneiang full | concurrency-1 | 1 | 1,668 | 1.04 | 1.41 | 0.00 | 5005 | PASS |
| Aneiang full | concurrency-16 | 16 | 9,882 | 2.77 | 4.28 | 0.00 | 29647 | PASS |
| Aneiang full | concurrency-64 | 64 | 11,700 | 7.54 | 9.88 | 0.00 | 35131 | PASS |
| Aneiang full | concurrency-128 | 128 | 12,604 | 14.12 | 17.96 | 0.00 | 37889 | PASS |
| Aneiang full | response-1024 | 32 | 11,021 | 4.40 | 6.27 | 0.00 | 33066 | PASS |
| Aneiang full | request-1024 | 32 | 9,519 | 5.16 | 7.00 | 0.00 | 28568 | PASS |
| Aneiang full | response-65536 | 32 | 5,327 | 13.10 | 25.85 | 0.00 | 15990 | PASS |
| Aneiang full | request-65536 | 32 | 3,597 | 16.48 | 24.98 | 0.00 | 10825 | PASS |
| Aneiang full | response-1048576 | 32 | 537 | 75.55 | 113.85 | 0.00 | 1633 | PASS |
| Aneiang full | request-1048576 | 32 | 291 | 162.35 | 258.48 | 0.00 | 891 | PASS |
| log-meta | plain | 32 | 11,104 | 4.33 | 5.78 | 0.00 | 33331 | PASS |
| log-request | post-64kb | 32 | 3,547 | 15.71 | 24.26 | 0.00 | 10665 | PASS |
| log-response | response-64kb | 32 | 4,442 | 17.73 | 27.79 | 0.00 | 13327 | PASS |
| log-sqlite | post-64kb | 32 | 3,605 | 15.66 | 27.93 | 0.00 | 10853 | PASS |
| waf-normal | normal | 32 | 11,928 | 3.95 | 4.94 | 0.00 | 35816 | PASS |
| waf-attack | /api/perf/plain?q=%27%20OR%201%3D1-- | 1 | 1 | 80.94 | 80.94 | 0.00 | 1 | FAIL |
| rate-fixed | plain | 64 | 11,175 | 8.12 | 12.28 | 0.00 | 33554 | PASS |
| rate-sliding | plain | 64 | 11,286 | 8.52 | 12.63 | 0.00 | 33871 | PASS |
| rate-token | plain | 64 | 11,531 | 8.28 | 11.57 | 0.00 | 34614 | PASS |
| rate-concurrency | plain | 64 | 11,980 | 7.54 | 11.03 | 0.00 | 35952 | PASS |
| retry | /api/perf/flaky/2 | 1 | 1 | 99.60 | 99.60 | 100.00 | 1 | FAIL |
| circuit | open-half-open-closed | 1 | 7 | 0.00 | 0.00 | 0.00 | 4 | PASS |
| soak | plain-5s | 64 | 12,374 | 7.48 | 9.98 | 0.00 | 61911 | PASS |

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
