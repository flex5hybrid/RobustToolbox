# Local v2 measurements

This draft fails the repeatability gate. Keep the results as diagnostics.

The reference is 17e9bdc, available on perf/v2-reference. The candidate for the scale sweep is 4f6e70b. The reference carries the same queue and process instrumentation but runs the earlier simulation, timers, rendering and encoding. The two builds were measured on Windows x64, Ryzen 5 3600, Radeon RX 6800 XT, 1280×720, .NET SDK 10.0.404 in Release. The sweep used loopback and seed 17. Other processes, including longer memory runs, were active. The numbers combine several changes. See the individual draft descriptions for isolated pairs and their limitations.

## Controls and status

| S1-32 control | First p99 | Second p99 | Absolute change |
| --- | ---: | ---: | ---: |
| Earlier instrumentation, 30 s + 180 s | 5.831 ms | 6.372 ms | 9.28% |
| Reference, disjoint affinity, 30 s + 180 s | 5.533 ms | 5.124 ms | 7.38% |

Both exceeded the 5% noise threshold. The harness stops comparisons for unstable cases. A quiet dedicated machine is needed to evaluate release thresholds. The draft does not claim seven accepted pairs or certified frame pacing. Delays in the generator and unconsumed input can persist across frames because the v2 simulation consumes one input per tick.

On the 4f6e70b candidate, one separate 5 s + 20 s probe with instrumentation off and on yielded other-peer p99 snapshot intervals of 50.885 and 50.706 ms. ACK age p95 was 41.235 and 24.209 ms. This pair does not establish a bound on observer overhead.

## Short scale sweep

One pair per row. S0–S4 had 2 seconds of warm-up and 4 seconds of sampling. S5 used a fresh process for 4 seconds, with either unknown cache state or a pre-read of files, and identical glTF bytes under distinct paths or one repeated path. S6 here is only a 65-second reconnect probe. Time values are in microseconds. Positive reductions favor B. The input driver drain was lengthened for S2–S6 to distinguish delayed acknowledgements from permanently missing data. Each pair used the same driver on both sides.

| Case | Primary | A | B | Reduction |
| --- | --- | ---: | ---: | ---: |
| S0-0 | server.tick:p99 | 12.9 | 3.2 | +75.2% |
| S0-1 | server.tick:p99 | 217.9 | 90.1 | +58.7% |
| S0-2 | server.tick:p99 | 432.7 | 115.3 | +73.4% |
| S1-1 | server.tick:p99 | 277.6 | 184.5 | +33.5% |
| S1-32 | server.tick:p99 | 9,883.6 | 291.8 | +97.0% |
| S1-64 | server.tick:p99 | 30,163.3 | 431.3 | +98.6% |
| S1-8 | server.tick:p99 | 994.1 | 129.8 | +86.9% |
| S2-delay | others_interval_us:p99 | 64,087.0 | 50,504.0 | +21.2% |
| S2-slow | others_interval_us:p99 | 64,129.0 | 50,808.0 | +20.8% |
| S3-1024-dense | server.step:p99 | 1,822.7 | 30.5 | +98.3% |
| S3-1024-sparse | server.step:p99 | 152.6 | 32.4 | +78.8% |
| S3-128-dense | server.step:p99 | 49.8 | 41.1 | +17.5% |
| S3-128-sparse | server.step:p99 | 138.9 | 13.7 | +90.1% |
| S3-8-dense | server.step:p99 | 77.6 | 17.7 | +77.2% |
| S3-8-sparse | server.step:p99 | 56.8 | 28.2 | +50.4% |
| S3-8192-dense | server.step:p99 | 9,214.8 | 79.0 | +99.1% |
| S3-8192-sparse | server.step:p99 | 2,377.2 | 31.4 | +98.7% |
| S4-1024-default | client.draw:p50 | 933.8 | 526.1 | +43.7% |
| S4-1024-sparse | client.draw:p50 | 1,000.6 | 102.7 | +89.7% |
| S4-128-default | client.draw:p50 | 189.4 | 106.0 | +44.0% |
| S4-128-sparse | client.draw:p50 | 286.3 | 50.3 | +82.4% |
| S4-4096-default | client.draw:p50 | 3,239.3 | 1,764.9 | +45.5% |
| S4-4096-sparse | client.draw:p50 | 3,438.0 | 281.2 | +91.8% |
| S5-1-default-fresh | client.first_frame:p50 | 510,223.4 | 576,379.0 | -13.0% |
| S5-1-default-preload | client.first_frame:p50 | 2,169,985.0 | 525,360.0 | +75.8% |
| S5-16-default-fresh | client.first_frame:p50 | 385,733.6 | 514,517.9 | -33.4% |
| S5-16-default-preload | client.first_frame:p50 | 392,268.7 | 561,458.8 | -43.1% |
| S5-64-default-fresh | client.first_frame:p50 | 531,755.9 | 619,453.2 | -16.5% |
| S5-64-default-preload | client.first_frame:p50 | 553,623.3 | 1,246,671.5 | -125.2% |
| S5-64-repeat-fresh | client.first_frame:p50 | 1,016,219.2 | 377,014.4 | +62.9% |
| S5-64-repeat-preload | client.first_frame:p50 | 407,134.0 | 424,573.8 | -4.3% |
| S6-8 | server.heap_bytes:p50 | 5,252,096.0 | 4,266,936.0 | +18.8% |

The S6 pilot ended with outstanding ACKs on seven clients. It cannot be accepted on heap size. With separate CPU masks on a follow-up run, all active clients reached the final ACK after the drain. The generator was late on 33 of 7,800 steps instead of 1,554. The performance of the original and updated 3D client with 1,024 objects and swap interval 1 remained outside the reference 16.67 ms frame target. Full view frame p99 went from 42.60 to 39.59 ms and sparse from 44.82 to 41.64 ms. First-frame time also regressed on several resource loads. Keep #53 and #54 under review.

## Where the time went

During the short S1-32 pair, mean broadcast work per simulation tick was 1,105.6 → 21.0 µs (95.5% → 35.4% of tick work). Encoding alone took 391.3 → 14.0 µs. The candidate measures publishing to ordered queues here. End-to-end delivery must be evaluated separately. For dense S3-8192, stepping accounted for 87.6% of reference work, averaging 1,781.4 → 30.6 µs per tick. Sparse S4-1024 spent 91.2% → 98.6% of frame duration in swap. The draw share fell from 8.25% to 0.82%. These are sums of wall durations over the corresponding window. Nested percentages do not add up to 100%.

## Follow-up graphics and spatial probes

S4 sparse, 1,024 objects, 8 players, swap interval 1, 30 s warm-up and 180 s measured. The display, server and load generator were assigned disjoint CPU masks. The two diagnostic processes saw different background activity. Median CPU drawing 585.5 → 57.5 µs, GPU 110 → 60 µs, draw count 1040 → 123. Frame p99 31.477 → 31.153 ms, swap p99 30.854 → 31.058 ms. Frames over 16.67 ms increased from 37.23% to 38.15%. The seven synthetic peers had no gaps or outstanding final ACKs, but p95 ACK age rose from 83.754 to 1112.608 ms. The generator was late 58 → 270 times. Each server had five invalid heap estimates. This is not a controlled comparison.

The separate --spatial check, with tiered compilation disabled, tested 8 to 8,192 colliders and two layouts at each scale. For dense 1,024, a median 559.7 µs build allocated 68,232 bytes and the mean eight-character step went from 280.57 to 12.54 µs. At dense 8,192 the corresponding figures were 7,920.8 µs, 541,392 bytes and 2090.99 to 17.74 µs. The smallest measured scale that used the tree in the controller was 16. This is not an empirically fixed optimum.

## Launch controls

Seven of the eight S5 cases exceeded 5% noise (5.56% to 38.44%). The remaining case, 64 references to one path with fresh processes and unverified OS cache, completed ten A/A and ten alternating comparisons with 4.96% noise. Median first frame A / B was 446.65 / 465.62 ms. The median of paired reductions was −2.53% (range −23.48% to +4.23%, two wins). All guard medians passed in this case, but it failed the main target. This comparison covers the whole stack, not #54 alone.

## Slow-peer diagnostics

Each run used a five-second warm-up plus a 65-second measurement, eight total peers and separate CPU masks. All peers that remained connected reached the final ACK with no observed snapshot gaps. Columns cover the seven unaffected peers only.

| Condition | Interval p99 A / B (ms) | ACK age p95 A / B (ms) |
| --- | ---: | ---: |
| Two-second read pauses | 63.928 / 50.441 | 93.637 / 100.329 |
| Nominal 80 ms RTT on one peer | 63.318 / 50.594 | 31.633 / 174.432 |

**The ACK regression blocks acceptance.** In the second candidate run the outbound FIFO wait p99 was 0.190 ms. Peer 2 had a 168.2 ms gap in generator sends starting at 53.992 s. The maximum player input backlog reached 21 commands at 54.31 s. This supports a pacing or host-load explanation, but it does not rule out a runtime contribution. Repeat with an isolated generator and matched send timestamps. Do not remove pending inputs or alter ACK semantics to reduce this statistic.

## One-hour diagnostics

Eight concurrent clients, one replacement per minute, 432,000 scheduled steps. All four servers ended with zero players, no telemetry losses and no observed snapshot gaps. None was a valid acceptance soak.

| Run | Revision | Late driver steps | Maximum final ACK deficit | RSS change | Negative heap estimates |
| --- | --- | ---: | ---: | ---: | ---: |
| A1 | a6efe12 | 110702 | 50 | −47.75% | 143 |
| B1 | 5404d3f | 1231 | 116 | −30.92% | 175 |
| A2 | 17e9bdc | 13974 | 775 | −29.93% | 46 |
| B2 | afa6ab1 | 9914 | 816 | −33.89% | 30 |

RSS compares medians in [60,660) and [3000,3600) seconds. A1 and B1 used different pacing code. A1 reconnected once more at the end. A2 and B2 ran concurrently with full collections every minute. Their sampled maximum player backlogs grew from 253 to 803 and 254 to 846 commands between windows. The old forced GC estimate was negative on 15 and 14 of 60 probes respectively. None of these runs exercised #57. Repeat two matched runs per final version. A smaller RSS cannot prove that the managed heap is stable.

cf1788b rejects negative estimates and computes retained bytes from the completed blocking GC after draining finalizers. A separate 185 s smoke test on the updated code yielded 798048, 804416 and 804888 bytes, no gaps and all eight final ACKs. This is a probe validation only. 8d6b700 also switches periodic heap_bytes from live estimates to the last completed GC size, including fragmentation. The collection index and fragmentation are recorded separately. A 125 s verification emitted 118 periodic samples after the first GC with no negative values, two retained samples (805144 and 829640 bytes) and all final ACKs. Use the same probe revision on both sides for future comparisons.

## Correctness

* Verified exact poses, velocity, yaw, grounded and ACK for 12,000 steps × eight players on bootstrap, sparse/dense 1,024 and sparse/dense 8,192. All 480,000 records matched. A separate 14-world probe checked another 134,400 measured character poses and camera rays against linear search.
* Static captures of the bootstrap room, two players and rotated overlapping geometry at the edges matched exactly on the same GPU. No channel tolerance was necessary. At frame 90 with two players the original submitted 12 draws. The candidate submitted 9 after static culling, with the same bitmap hash.
* The final mixed-client test matched the two receivers over 20 common ticks with the old server and 47 with the updated one. Both servers terminated with zero players after 12 aborts and two graphical sessions.
* 100 reloads of 16 unique models plus the final scene created and released 1,616 tracked meshes. No imbalance was observed in the tracked GL handles. This only tests explicit ownership.
* The locally combined spatial and v2 changes passed the Release solution build and all 5,105 tests. CI results and downstream content compatibility still require independent review.

## Dependency audit follow-up

The broader solution also reports NU1903 for its explicit [System.Text.Json 10.0.0 dependency](https://github.com/advisories/GHSA-mr7c-36pq-2g89) in Robust.Client, Robust.Server and Robust.Shared.Scripting. Track this independently from the standalone performance changes.

### ImageSharp

The existing 3.1.12 pin produces NU1902 and NU1903. The material reader passes encoded image bytes to ImageSharp. The glTF path does not independently restrict them to a particular codec. Review decoding and metadata exposure for non-bundled content. The local material path does not use either TIFF encoding or histogram equalization. Keep the central dependency warnings visible and audit other consumers separately.

The upstream advisories describe [metadata parsing](https://github.com/advisories/GHSA-gwg2-r3hj-4w44), [TIFF decoding](https://github.com/advisories/GHSA-v76p-62qx-wwq2), [BigTIFF decoding](https://github.com/advisories/GHSA-wmxv-xphr-5c9g), [image processing](https://github.com/advisories/GHSA-j3p4-wp97-rph4) and [two](https://github.com/advisories/GHSA-j9gm-c75j-xc9q) [encoders](https://github.com/advisories/GHSA-jjfr-hcj7-qf5w). The serviced 3.x line starts at 3.2.0 for these advisories. A separate local 3.2.1 test build stopped at the package's license check. No dependency or license settings were changed here. Before adopting the update, arrange a licensed build, rerun material tests, exact captures and S5, then review the dependency change separately.
