# Windows client memory pressure

## Scope

The QnBot runtime samples system-wide memory and QnBot-owned process memory separately. System memory load alone is not evidence that QnBot is the dominant consumer.

Every 10 seconds the runtime records:
- system memory load, total/available physical memory and available commit;
- QnBot private bytes, working set and managed heap;
- Gen2 collection delta, timer lag and thread-pool pressure.

## Hysteretic state telemetry

The state machine emits a log only when its state changes.

| State | Entry condition | Confirmation |
|---|---|---|
| Elevated | system memory load >= 90% OR available physical memory <= 256 MiB | 3 consecutive samples |
| Critical | system memory load >= 95% OR available physical memory <= 128 MiB | 2 consecutive samples |
| Recovery | system memory load <= 85% AND available physical memory >= 384 MiB | 3 consecutive samples |

Critical takes precedence over Elevated. Threshold separation and consecutive-sample confirmation reduce state flapping. A Critical state remains active until the stronger Recovery condition is confirmed; this first tranche intentionally favors conservative reporting over rapid state oscillation.

## Bounded degradation

The state transition now applies only bounded, reconstructible optional-work shedding:

| State | Cloud-sync baseline cache | Completed vision metadata | Optional OCR prewarm |
|---|---|---|---|
| Elevated | target <= 8 states / 25,000 records / 16 MiB | target <= 256 completed records | skip new and queued prewarms |
| Critical | target <= 4 states / 10,000 records / 8 MiB | target <= 64 completed records | skip new and queued prewarms |
| Recovery | no forced rebuild; future work resumes on demand | evicted records repopulate from durable sources | resume future prewarm |

The vision-cache trim removes only in-memory metadata entries whose download and OCR tasks have completed and whose prewarm lease is idle. It does not delete image files or source attachments. Active downloads, active OCR work, live conversation timelines, durable message history, order state, ShopId/session ownership, and send state are preserved.

System memory load is not treated as proof that QnBot owns the pressure. State-transition diagnostics now include QnBot private-memory share and managed-heap share separately, plus an explicit note that child/browser process attribution is not included in the in-process counters. The read-only Windows collector remains the source for top-process and browser-process correlation.

## Safety boundary

The policy does not:
- force garbage collection;
- terminate QianNiu, Chrome, WebView, or other processes;
- delete durable messages, knowledge, images, order state, or checkpoints;
- evict active buyer conversations or active send state;
- use pressure state to bypass ShopId/session authority or physical-send gates.

The existing TTL maintenance remains authoritative. Memory-pressure trimming is an additional bounded best-effort reduction, not a replacement for normal retention.

## Validation still required

- Windows runtime tests for threshold entry, hysteresis, critical transition and recovery.
- Correlation of system pressure with QnBot private bytes, managed heap and child/browser processes on the affected 4 GiB host.
- Long-run stress validation that durable message/checkpoint data, active conversations, in-flight downloads/OCR and pending sends survive repeated elevated/critical/recovery transitions.
