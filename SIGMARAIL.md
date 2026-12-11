# SigmaRail's copy of the Alpaca brokerage

This repository is a copy of [QuantConnect/Lean.Brokerages.Alpaca](https://github.com/QuantConnect/Lean.Brokerages.Alpaca),
licensed under the Apache License, Version 2.0 (`LICENSE`). SigmaRail's LEAN image
(`ghcr.io/sigmarail/lean/lean-clickhouse`, built by [SigmaRail/Lean](https://github.com/SigmaRail/Lean))
builds it at a pinned commit and adds its DLLs to the engine, so paper deployments trade through Alpaca.

## Branches

- `master` mirrors upstream's `master`, unchanged.
- `SigmaRail/master` is upstream plus SigmaRail's changes. The image is built from a commit on it.

## What SigmaRail changed

Each change is its own commit whose subject starts with `SigmaRail:`, and every changed file says
"Modified by SigmaRail" with what changed. New files are marked as SigmaRail additions.

1. Built against the SigmaRail/Lean checkout beside this one, not the QuantConnect.Lean.Engine NuGet package.
2. The subscription check is removed: `ValidateSubscription()` posted machine and network details to
   QuantConnect's `modules/license/read` and stopped the engine without a QuantConnect subscription.
   The brokerage now needs no QuantConnect account, token or network call.
3. The `alpaca-api-url` config key moves every Alpaca address to one host, for tests against a stub of Alpaca.
   It takes only a host on this machine (a loopback address or `localhost`) or, when the engine runs in a container,
   the IP address of a container on a Docker network the engine is on. It refuses any other host, host names
   included, since a DNS search domain can complete a name with no dot to a host off the machine. Empty, the
   brokerage uses Alpaca's own addresses.
4. Each order and replace sends `client_order_id = {Lean tag}|{12-hex nonce}` (`AlpacaClientOrderId`), the tag
   empty for an untagged order. A tag over 115 characters fails the order or the replace; nothing is sent.
5. Open orders read from Alpaca get back the tag their `client_order_id` carries.
6. After the order stream reconnects, Lean's open orders are brought up to date with Alpaca: the replaces, fills,
   cancels, expiries and rejections whose trade updates were lost while it was down reach Lean as order events
   (`AlpacaBrokerage.Reconcile.cs`). Lean's own orders are known by their `client_order_id`, so an order whose call
   is in flight is never taken for one placed outside Lean, and the call reads its order back if the stream dropped
   meanwhile. A failed read is tried again. The reconnect is reported only once the open orders could be listed and
   the stream stayed up through the reconcile.
7. A new order whose request fails, its answer lost on the way back for example, is looked up by its
   `client_order_id`: if Alpaca holds it, it is Submitted under Alpaca's id; it ends Invalid only if Alpaca answers
   not-found twice, 2 s apart. If Alpaca can't be asked (three failed lookups), the order's state is unknown: the
   brokerage sends an Error message (`OrderStateUnknown`), which stops the algorithm, and leaves the order as it is.
   A refusal, a 4xx answer such as 422 or 403 (not a 408 or 429), is looked up too, since it may be of the client's
   resend of a request Alpaca took, but one not-found answer stands, with no wait, and if Alpaca can't be asked the
   order ends Invalid with a warning (`OrderRefusedUnconfirmed`) instead of stopping the algorithm.
8. An order call held while the stream is down, and still held after 10 minutes, ends Invalid (a place) or returns
   false (an update or a cancel).

The tests for these are in `QuantConnect.AlpacaBrokerage.Tests/SigmaRail/`, category `SigmaRailOffline`.
They need no Alpaca account. `.github/workflows/sigmarail.yml` runs them, and fails if a QuantConnect
license check comes back.

## Taking upstream fixes

```bash
git remote add upstream https://github.com/QuantConnect/Lean.Brokerages.Alpaca.git   # once
git fetch upstream
git switch master && git merge --ff-only upstream/master && git push origin master
git switch -c sync/upstream-<date> SigmaRail/master && git merge master
```

Open a pull request from that branch into `SigmaRail/master`. Merge, never rebase, so SigmaRail's commits
stay as they are. Conflicts can only be in the code SigmaRail changed. Once it is merged, move the pin in
SigmaRail/Lean to the new commit; that builds and publishes a new image.
