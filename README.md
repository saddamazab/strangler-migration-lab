# Strangler Fig Migration Lab

[![Build and test](https://github.com/saddamazab/strangler-migration-lab/actions/workflows/ci.yml/badge.svg)](https://github.com/saddamazab/strangler-migration-lab/actions/workflows/ci.yml)

**The new calculator agrees with the old one for 19 and 21 members. What happens at 20?**

Three ASP.NET Core processes let you move a fictional pricing operation out of a legacy application without changing the client endpoint. Reproduce a boundary defect, block promotion, replace only the pricing service, then move a small cohort of requests. The exercise uses invented rates and group keys. No policies, payments or customer records are involved.

```mermaid
flowchart TD
    C[Client] -->|GET estimate| F[Edge facade]
    F -->|Legacy or fallback| L[Monolith shim]
    F -->|Selected canary users| P[Extracted pricing service]
    F -->|Shadow mode| Q[Bounded comparison queue]
    Q -->|Read only| P
    Q -->|Report differences| S[Rollout window]
    S -->|Permit or block canary| F
```

## Start the services

Use Docker Compose. Only the edge is published, on loopback. The three services run the same small image in different roles, so each can be stopped and replaced separately.

```sh
docker compose up -d --build
docker compose logs -f
```

Once all three are listening, press Ctrl+C to stop following logs. Alternatively, build with the .NET 10 SDK using `dotnet build -c Release` and launch one command per terminal.

```sh
APP_ROLE=legacy dotnet bin/Release/net10.0/Migration.dll
APP_ROLE=pricing dotnet bin/Release/net10.0/Migration.dll
APP_ROLE=edge dotnet bin/Release/net10.0/Migration.dll
```

Local ports are 4411 for legacy, 4412 for pricing and 4410 for the edge. The walkthrough below uses Bash, curl and a fresh edge at revision 0.

## 1. Compare prices without changing the answer

```sh
edge=http://127.0.0.1:4410
curl -sS -X PUT "$edge/rollout/shadow?expected=0&percent=0"
for n in 19 20 21; do
  curl -si -H "X-Demo-Group: G-7" "$edge/estimate/$n"
done
curl -sS "$edge/rollout"
```

The response headers show `X-Served-By: legacy` every time. The facade returns the old price and puts a comparison into a background queue. Repeat the last GET until `pending` is zero. Look at `firstDifference`.

| Members | Legacy annual halalas | Trial annual halalas | Result |
| ---: | ---: | ---: | --- |
| 19 | 1,926,828 | 1,926,828 | Match |
| 20 | 1,916,400 | 2,028,240 | Difference |
| 21 | 2,012,220 | 2,012,220 | Match |

The old rate drops at 20 members. The trial version starts the discount one member late. The difference is 111,840 halalas, or SAR 1,118.40 annually. Both implementations use checked integer arithmetic. Groups above 100 receive a valid ineligible result with a null price.

```sh
curl -i -X PUT "$edge/rollout/canary?expected=1&percent=10"
```

Expect HTTP 409. The failed change leaves revision 1 intact. Every control request includes the expected revision to protect against an operator editing a stale plan. Check `GET /rollout` for the current value if you repeat any step.

## 2. Replace the calculator independently

```sh
PRICING_BUILD=aligned docker compose up -d --no-deps pricing
docker compose logs pricing
```

For the SDK version, stop only the pricing process and restart it with `PRICING_BUILD=aligned APP_ROLE=pricing dotnet bin/Release/net10.0/Migration.dll`. Wait for the replacement to listen before starting a clean comparison window.

```sh
curl -sS -X PUT "$edge/rollout/shadow?expected=1&percent=0"
for n in 19 20 21; do
  curl -sS -H "X-Demo-Group: G-7" "$edge/estimate/$n"
done
curl -sS "$edge/rollout"
```

Wait for `ready: true`. The three boundary cases must match under one build with no outstanding samples, missing comparisons or failures. A fresh shadow window resets the evidence. Late reports from an earlier revision are ignored.

## 3. Send a stable cohort to the extracted service

```sh
curl -sS -X PUT "$edge/rollout/canary?expected=2&percent=10"
curl -si -H "X-Demo-Group: G-7" "$edge/estimate/20"
curl -si -H "X-Demo-Group: G-1" "$edge/estimate/20"
```

G-7 lands in bucket 4 and gets pricing. G-1 lands in bucket 70 and stays on legacy. Repeat both requests. The bucket stays constant across requests and restarts. Ten percent describes a fraction of 100 buckets. It cannot guarantee an exact share of traffic. At 100 percent, a healthy approved pricing service can respond with the legacy service stopped.

## 4. Break a dependency, recover and roll back

```sh
docker compose stop pricing
curl -si -H "X-Demo-Group: G-7" "$edge/estimate/20"
docker compose start pricing
```

Expect a legacy price and `X-Fallback: unavailable` while pricing is offline. After pricing is listening again, try the same call and look for `X-Served-By: pricing`. A pricing build other than the one approved in shadow also triggers fallback. When neither service can supply a trusted result, the edge returns 503.

```sh
curl -sS -X PUT "$edge/rollout/legacy?expected=3&percent=0"
curl -si -H "X-Demo-Group: G-7" "$edge/estimate/20"
docker compose down
```

Rollback returns new requests to legacy without redeploying the facade. In-flight requests retain the plan that admitted them.

## Test it

Use the .NET 10 SDK and Python 3.11 or later on Linux. No third-party packages are required.

```sh
dotnet build -c Release
python3 test_rollout.py
```

[Nine integration tests](test_rollout.py) start isolated Kestrel processes on temporary loopback ports. They stop and replace dependencies, reject stale controls, compare cohort assignments and verify a full cutover while the legacy process is offline.

## Read the implementation

- [Program.cs](Program.cs) chooses a process role, validates inputs and routes a single stable API. Only the synthetic member count reaches either calculator.
- [Rates.cs](Rates.cs) implements the original monthly and extracted annual pricing rules. The target includes a selectable defect to make differences reproducible.
- [Rollout.cs](Rollout.cs) assigns buckets and guards state changes under one lock. The revision check prevents lost control updates. A new edge process starts in legacy mode.
- [Upstreams.cs](Upstreams.cs) limits each dependency call to two seconds and queues up to 32 shadow reads. A full queue drops the sample and blocks promotion. A fallback can consume a second timeout budget.

## What a real rollout would need

This learning project has one edge replica, in-memory controls and no operator authentication. Keep it local. A production rollout would require protected, audited controls, coordinated revisions across replicas, trusted immutable build identities, representative comparison windows, latency and error thresholds, and a rehearsed rollback. Measure the spare capacity of the legacy path before using it for fallback. The three boundary checks illustrate an acceptance rule and provide no statistical guarantee. Never mirror a request that can create a policy or charge a customer.
