# Phone tile-cache eviction plan

Research only - nothing implemented. Written 2026-09-12 from a user observation that is correct
and, as it turns out, understated.

## 1. The problem, as stated

> "I live in Ostrava and load the map there a hundred times. I then drive to Prague using
> navigation. It loads tiles the whole way, and replaces all the Ostrava tiles - which are used
> regularly - with tiles that will be viewed once and never again."

## 2. What the two caches actually do today

They do **not** share a policy, which matters because the fix differs for each.

| | policy today | cap | cost of a miss |
|---|---|---|---|
| `DiskTileCache` (rendered pixels + labels) | **LRU** - `_index[key]` is bumped on read (`:318`) *and* write (`:394`) | 500 | ~1.5 s CPU re-render |
| `SourceTileDiskCache` (`.br4` / terrain / raster) | **FIFO** - timestamp deliberately *not* bumped on read | 1000 | network round trip |

Both evict with `OrderBy(timestamp).Take(overflow)` (`DiskTileCache.EvictIfNeededLocked`).

**The source cache is FIFO for a real reason**: its single timestamp doubles as the 7-day TTL
field, so bumping it on read would falsely refresh freshness. Any recency/frequency policy there
must first **split that field into `fetchedAt` (freshness) and `lastUsed`/`useCount`
(eviction)**. This is the one structural prerequisite for everything below.

## 3. The problem is worse than "some pollution"

At z16 and 50°N a tile is ~390 m across. Ostrava->Prague is ~300 km, and navigation shows roughly
3 tiles across with overscan:

```
300 km / 0.39 km ≈  750 tiles of corridor
× ~3 wide        ≈ 2250 tiles
```

**One drive overwrites a 500-entry cache about four times over**, and the 1000-entry source cache
twice. This rules out a whole class of answers: no weighting of recency saves you, because by the
end of the trip *every* surviving entry is a trip tile. Any policy that lets a fresh single-use
item displace a 100-times-used item loses everything, guaranteed.

This is the classic **LRU sequential-flooding / scan-resistance** failure - the same thing
databases hit on full table scans. It is well studied, which is good news.

## 4. The idea that satisfies the "don't re-render it four times" constraint

The user's own constraint rules out naive LFU:

> "while still caching tiles when they are needed, without them needing to be re-rendered four
> times until they are used enough for them to fit into the cache"

The literature's answer is to **separate admission from retention**:

> Every tile is written on first sight. But *staying* in the valuable part of the cache is earned.

So the drive is still fast, panning back during the drive still hits cache, nothing re-renders
repeatedly. Trip tiles simply never get promoted into the region where Ostrava lives.

## 5. Generic policies, cheapest first

**Segmented LRU (SLRU)** - the cheapest real fix. Split into probationary (~20%) and protected
(~80%), both LRU. New tiles land in probationary; a *second* hit promotes to protected; protected
evictions demote rather than delete. Single-use trip tiles churn inside the small probationary
segment and never reach Ostrava. ~30 lines, no new data structures. **This is the recommended
core change.**

**Ghost entries (2Q-style)** - keep the *keys* of recently evicted tiles with no payload (~20 B vs
~30 KB). A key coming back is proof of re-reference, so admit it straight to protected. It is the
only cheap way to distinguish "genuinely new" from "was here, got flushed, is wanted again".

**W-TinyLFU** (Caffeine's policy) - the state of the art for exactly this. Small LRU window (~1%)
admits everything; on eviction from the window a Count-Min Sketch (4-bit counters) compares the
candidate's frequency against the main cache's victim, and the lower one loses. Prague (freq 1) vs
Ostrava (freq 100) -> Prague dropped. Sketch is ~8 KB for 1000 entries. **Requires periodic
halving of all counters** ("aging") or Ostrava becomes unbeatable and moving house permanently
breaks the cache.

**ARC** - self-tuning recency/frequency balance via two ghost lists. Elegant; more machinery than
this needs, and IBM patented it (filed ~2003, so expiring, but it is why ZFS uses a variant).

**LIRS** - uses reuse *distance* rather than recency. Very strong scan resistance, notably more
complex.

**GreedyDual-Size-Frequency** - from web-proxy literature; the only family that explicitly weighs
**cost and size**. Relevant twice over here: the two caches have very different miss costs, and
*within* the rendered cache a dense city tile costs far more to rebuild than an empty rural one.
"Keep the tile that took 1500 ms to render over the one that took 200 ms" is a real win orthogonal
to everything above.

## 6. Domain levers a generic cache library cannot use

This is where the leverage actually is - none of the algorithms above know what a tile *is*.

**Count distinct days/sessions, not raw hits.** Highest value per unit of effort. A 4-hour drive
generates enormous raw access counts for Prague; "on how many distinct days was this area viewed"
gives Ostrava 100 and Prague 1. That metric encodes the user's own intuition directly, and it is
one extra column in the index TSV.

**The app knows when you are driving.** `RouteModule` knows a route is active; GPS knows the
speed. Tiles fetched under those conditions can go to a separate scratch budget discarded when
navigation ends. Crude, but it attacks the exact scenario with information no generic policy can
have. If Prague later matters, it gets browsed outside navigation and earns its place normally.

**Zoom level is a value signal.** z5-z11 tiles are few, cover enormous area, and are needed for
every zoom-out from anywhere. z16-17 are numerous and hyper-local. A retention bonus or small
reserved budget for low zoom keeps "zoomed-out Czechia" permanently instant for very few entries.

**Spatial home anchoring.** Track usage per coarse cell (z10, ~20-40 km) and reserve a fraction of
the cache for the top-N cells by session count, making the home area structurally un-evictable by
a trip. Needs care so it adapts when the user moves.

**Explicit pinned offline areas.** What OsmAnd / Organic Maps / Google Maps all do. For a *hiking*
app this is arguably a wanted feature regardless, and it sidesteps heuristics entirely for the
cases that matter most. Precedent exists: SettingsPage already has manual cache-clear buttons.

## 7. Two implementation constraints found in the code

**The source cache's timestamp must be split in two** (see §2) before any policy change there.

**Frequency data has to persist across restarts.** A session-scoped counter forgets Ostrava's 100
visits every launch, which defeats the entire point given the usage pattern is "months at home,
occasional trip". This argues *against* jumping straight to a Count-Min Sketch: a sketch's
advantage is tracking *non-resident* keys, but the index TSV only covers resident ones. A per-key
count column in the existing index is far simpler and captures most of the value; the sketch only
earns its complexity once ghost-key tracking is also wanted.

Minor: both caps are **counts**, not bytes, while tile sizes vary a lot. `GetStats` already
computes bytes, so a byte budget is available and would interact better with cost-aware policies.

## 8. Suggested staging

1. **Session/day-counted SLRU** in both caches, plus splitting the source cache's dual-purpose
   timestamp. Small diff, no new files, directly fixes the stated scenario.
2. **Low-zoom reservation** - a handful of entries, disproportionate perceived benefit.
3. **Navigation-scratch partition** if (1) proves insufficient under real driving.
4. **Ghost keys, then W-TinyLFU** only if measurement says they are still needed.

## 9. How to validate without guessing

Cache policy is pure logic over a request trace, which fits this repo's existing desktop-gate
discipline perfectly: log tile requests on device, then replay the trace through candidate
policies in `Br4Decoder` and compare hit rates. That allows testing the exact
Ostrava -> Prague -> Ostrava pattern synthetically, and tuning constants like "20% probationary"
from data rather than taste, before anything touches the phone.
