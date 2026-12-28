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

## Safety boundary

This tranche is telemetry-only (action=observe_only). It does not:
- force garbage collection;
- terminate QianNiu, Chrome, or other processes;
- clear durable messages, knowledge, order state, or checkpoints;
- evict active buyer conversations or active send state.

A future staged-degradation change must invoke only independently audited, reconstructible-cache maintenance APIs, use per-cache budgets and cooldowns, preserve active ShopId/session ownership, and report before/after counts. The existing periodic TTL maintenance remains authoritative until that work is separately tested.

## Validation still required

- Unit/runtime validation of threshold entry, hysteresis and recovery on Windows.
- Correlation of system pressure with process private bytes and managed heap on the affected 4 GiB host.
- Stress validation that durable message/checkpoint data, active conversations and pending sends survive any later cache-shedding stage.
