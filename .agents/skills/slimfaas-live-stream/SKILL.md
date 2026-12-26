---
name: slimfaas-live-stream
description: Use when changing the SlimFaas Live Stream map, replica placement, traffic markers, admission counters, camera or responsive dashboard layout. Preserve visual identity during scaling and verify it in a browser.
---

# Keep Live Stream stable during scaling

A user should be able to watch one replica without tracking it across the
screen. With a fixed viewport, camera and set of workloads, every surviving
replica must keep its screen coordinates across inventory and traffic updates.

## Design

- Identify a pod by its function and pod name. Network identities can rotate.
  Keep cells from the last committed view. Allocate newcomers to free cells
  after reserving survivors. Leave a gap when the middle replica disappears.
- Keep the function origin and neighboring cards fixed. Reserve space for
  ordinary growth and add capacity outside occupied boxes for larger bursts.
  Keep new replicas discoverable from the function. Avoid hidden instance caps.
- Keep the camera under user control after the initial fit. Do not pan,
  recenter, resize the toolbar or reframe the graph on a scale event.
- Use the same coordinates for drawing, hit testing, selection and traffic
  endpoints. A removed pod must cease to be clickable. Drop its data.
- Reserve a fixed line for occupancy. Keep the circle, bar, name and dispatch
  share aligned as the limit changes. Pair color with a readable value or
  symbol. Keep readiness separate from the ability to accept new requests.

## Verify

From `src/SlimFaas/ClientApp`, run the following with Chromium installed.

```bash
npm test
npm run build
npm run test:e2e -- --grep 'live scaling|HTTP admission'
```

1. Reuse a single Live Stream session and focus once. Step through 1 → 3 → 2
   → 1, remove the middle pod, insert a name that sorts first and shuffle the
   payload. Compare the rendered centers by name at phone and desktop widths.
   Include the camera transform and the canvas position in the comparison.
2. Exercise zero, a new row and an overflow block. Click an unchanged center,
   check the selected actor and follow a request to that same replica.
3. Inspect 7/8, 8/8, 79/100, 80/100, 99/100 and 100/100. Check measured
   text widths against the allocated space. Include unknown limits, a full
   row and a dense grid. Check that controls and labels do not overlap.

Keep existing layout, route and accessibility tests. See
[dashboard validation](../../../docs/dashboard-validation.md) for the dense
map load check and [operator guide](../../../docs/user-interface.md) for
the meaning of each indicator.
