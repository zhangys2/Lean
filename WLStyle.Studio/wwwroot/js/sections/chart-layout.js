// Pure vertical layout for the Studio chart panes. No DOM or browser access: the node
// unit test imports this module directly.
//
// Candles keep the top of the pane. Volume and the oscillator families share the bottom
// region: volume takes the lowest slice, then one band per oscillator family, split evenly.
// Every band is returned as scaleMargins fractions (top/bottom measured from the pane edges).

/** Fraction of the pane height reserved for volume plus oscillator bands. */
export const BottomRegion = 0.40;

/** Fraction of the pane height the volume histogram occupies when present. */
export const VolumeBand = 0.08;

/** Chart height in pixels grows per oscillator family, within a bounded pane. */
export const BaseHeight = 360;
export const HeightPerFamily = 110;
export const MaxHeight = 720;

/**
 * @param {string[]} families oscillator family names, in request order
 * @param {boolean} volume whether a volume histogram is plotted
 * @returns {{bands: {scaleId: string, family: string, top: number, bottom: number}[],
 *            candle: {top: number, bottom: number}, volume: {top: number, bottom: number},
 *            height: number}}
 */
export function oscillatorLayout(families, volume) {
  const names = Array.isArray(families) ? families : [];
  const hasVolume = !!volume;
  const count = names.length;
  const bottom = count > 0 ? BottomRegion : (hasVolume ? VolumeBand + 0.02 : 0.1);
  const volumeHeight = hasVolume ? Math.min(VolumeBand, bottom) : 0;
  const bandHeight = count > 0 ? (bottom - volumeHeight) / count : 0;
  const bands = names.map((family, index) => ({
    scaleId: `studio-osc-${index}`,
    family: String(family),
    top: 1 - (volumeHeight + (index + 1) * bandHeight),
    bottom: volumeHeight + index * bandHeight
  }));
  return {
    bands,
    candle: { top: 0.05, bottom },
    volume: { top: 1 - volumeHeight, bottom: 0 },
    height: Math.min(MaxHeight, BaseHeight + count * HeightPerFamily)
  };
}