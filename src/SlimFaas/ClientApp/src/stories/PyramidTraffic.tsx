import { useEffect, useMemo, useState } from 'react';
import NetworkMap from '../components/NetworkMap';
import { makePyramidFixture, pyramidFrame, PYRAMID_INTERVAL, type PyramidMode } from '../lib/fixtures';
import { SPEEDS } from '../lib/traffic';

export default function PyramidTraffic({ count, mode = 'requests' }: { count: number; mode?: PyramidMode }) {
  const fixture = useMemo(() => makePyramidFixture(count), [count]);
  const [frame, setFrame] = useState(() => pyramidFrame(fixture, 0, mode));
  useEffect(() => {
    let wave = 1;
    const timer = setInterval(() => {
      const next = pyramidFrame(fixture, wave++, mode);
      // Keep links visible through both legs of a slow request.
      const waves = Math.ceil(2 * SPEEDS.Slow / PYRAMID_INTERVAL) + 1;
      const history = Math.max(count, waves * next.activity.length);
      setFrame(previous => ({
        ...next, activity: [...previous.activity, ...next.activity].slice(-history),
      }));
    }, PYRAMID_INTERVAL);
    return () => clearInterval(timer);
  }, [fixture, mode, count]);
  return <NetworkMap {...fixture} {...frame} />;
}
