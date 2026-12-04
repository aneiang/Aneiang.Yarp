# Aneiang.Yarp First Batch Performance Results

- Generated: 2026-12-04 22:55:22
- Runtime: 8.0.25; processors: 12
- Regular duration: 3s; soak duration: 5s

| Group | Scenario | C | RPS | P95 ms | P99 ms | Non-success % | Backend calls | Check |
|---|---|---:|---:|---:|---:|---:|---:|---|
| Aneiang full | concurrency-1 | 1 | 1,580 | 1.16 | 1.79 | 0.00 | 4741 | PASS |
| Aneiang full | concurrency-16 | 16 | 9,335 | 3.40 | 4.95 | 0.00 | 28014 | PASS |
| Aneiang full | concurrency-64 | 64 | 11,607 | 8.11 | 10.71 | 0.00 | 34833 | PASS |
| Aneiang full | concurrency-128 | 128 | 11,954 | 15.49 | 19.16 | 0.00 | 35942 | PASS |
| Aneiang full | response-1024 | 32 | 10,827 | 4.87 | 6.62 | 0.00 | 32490 | PASS |
| Aneiang full | request-1024 | 32 | 8,951 | 5.91 | 8.68 | 0.00 | 26877 | PASS |
| Aneiang full | response-65536 | 32 | 5,187 | 15.39 | 26.86 | 0.00 | 15596 | PASS |
| Aneiang full | request-65536 | 32 | 3,688 | 14.93 | 22.96 | 0.00 | 11086 | PASS |
| Aneiang full | response-1048576 | 32 | 477 | 96.71 | 112.27 | 0.00 | 1447 | PASS |
| Aneiang full | request-1048576 | 32 | 281 | 171.89 | 224.87 | 0.00 | 858 | PASS |
| log-meta | plain | 32 | 10,976 | 4.80 | 6.37 | 0.00 | 32934 | PASS |
| log-request | post-64kb | 32 | 3,490 | 15.47 | 23.14 | 0.00 | 10481 | PASS |
| log-response | response-64kb | 32 | 5,165 | 12.84 | 25.19 | 0.00 | 15501 | PASS |
| log-sqlite | post-64kb | 32 | 3,539 | 16.48 | 27.31 | 0.00 | 10629 | PASS |
| waf-normal | normal | 32 | 10,303 | 5.30 | 7.91 | 0.00 | 30922 | PASS |
| waf-attack | /api/perf/plain?q=%27%20OR%201%3D1-- | 1 | 1 | 100.79 | 100.79 | 0.00 | 1 | FAIL |
| rate-fixed | plain | 64 | 11,287 | 8.98 | 12.17 | 0.00 | 33876 | PASS |
| rate-sliding | plain | 64 | 11,395 | 8.82 | 11.68 | 0.00 | 34210 | PASS |
| rate-token | plain | 64 | 11,800 | 7.93 | 10.44 | 0.00 | 35445 | PASS |
| rate-concurrency | plain | 64 | 9,898 | 12.56 | 16.95 | 0.00 | 29705 | PASS |
| retry | /api/perf/flaky/2 | 1 | 1 | 142.47 | 142.47 | 100.00 | 1 | FAIL |
| circuit | open-half-open-closed | 1 | 7 | 0.00 | 0.00 | 0.00 | 4 | PASS |
| soak | plain-5s | 64 | 11,376 | 8.77 | 11.55 | 0.00 | 56926 | PASS |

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
