// Pure pane plan for the per-symbol Studio chart. No DOM or browser access: the node unit test
// imports this module directly.
//
// Lightweight Charts 5 stacks panes inside one chart: every pane keeps its own value axis and the
// panes share the single time axis at the bottom. Price keeps the top pane with its overlays and
// trade markers, volume gets a short pane below it, and every oscillator family owns one pane of its
// own, in request order. Nothing shares a value axis, so no line can be squeezed into someone else's
// scale.
//
// The plan answers one question: given the height the caller can spare, how tall is each pane? Two
// reference layouts describe the answer at full size and at the compact size a short window forces,
// and every height in between is a linear blend of the two. Below the compact layout the stack stops
// shrinking, so a value axis never collapses into a sliver.

/** Default chart height when the caller has no opinion; the Charts tab overrides it. */
export const DefaultChartHeight = 640;

/** Reference pane heights at a comfortable chart size. */
export const PriceHeight = 200;
export const VolumePaneHeight = 76;
export const OscillatorPaneHeight = 104;

/** Reference pane heights at the compact size a short window forces. */
export const CompactPriceHeight = 180;
export const CompactVolumeHeight = 48;
export const CompactOscillatorHeight = 64;

export const PriceScaleMargins = { top: 0.10, bottom: 0.08 };
export const VolumeScaleMargins = { top: 0.18, bottom: 0 };
export const OscillatorScaleMargins = { top: 0.12, bottom: 0.08 };

const PriceTitle = 'Price';
const VolumeTitle = 'Volume';

const blend = (compact, full, ratio) => Math.round(compact + (full - compact) * ratio);

/**
 * Builds the pane stack for one artifact.
 *
 * Every pane carries the height it should occupy for `availableHeight` and the stretch factor to
 * hand the chart: the heights sum exactly to the planned height, so the panes tile the box with no
 * gap and no overlap, and their ratios survive the library's proportional layout.
 *
 * A caller that measures its own box (a full-window chart) passes `grow: false`: the stack then fits
 * that height instead of asking for room, and below the compact layout the panes keep the compact
 * ratios and shrink together rather than one pane collapsing.
 *
 * @param {string[]} families oscillator family names, in artifact order
 * @param {boolean} volume whether a volume histogram is plotted
 * @param {number} [availableHeight] chart height the caller can give the stack
 * @param {{grow?: boolean}} [options] `grow: false` never asks for more height than offered
 * @returns {{height: number, price: number, volume: number,
 *            panes: {role: string, family: string|null, title: string, height: number,
 *                    stretch: number}[]}}
 */
export function panePlan(families, volume, availableHeight = DefaultChartHeight, { grow = true } = {}) {
  const names = Array.isArray(families)
    ? families.filter((family) => family != null).map((family) => String(family))
      .filter((family) => family.length > 0)
    : [];
  const hasVolume = !!volume;
  const requested = Number.isFinite(availableHeight) && availableHeight > 0
    ? Math.round(availableHeight)
    : DefaultChartHeight;

  const full = PriceHeight + (hasVolume ? VolumePaneHeight : 0) + names.length * OscillatorPaneHeight;
  const compact = CompactPriceHeight + (hasVolume ? CompactVolumeHeight : 0)
    + names.length * CompactOscillatorHeight;
  // The blend ratio is chosen so the pane weights add up to the height the caller offered.
  const wanted = grow ? Math.max(compact, requested) : Math.max(1, requested);
  const ratio = full > compact
    ? Math.min(1, Math.max(0, (Math.max(compact, wanted) - compact) / (full - compact)))
    : 1;
  const height = grow ? (wanted >= full ? wanted : Math.max(compact, wanted)) : wanted;

  const weights = {
    price: blend(CompactPriceHeight, PriceHeight, ratio),
    volume: hasVolume ? blend(CompactVolumeHeight, VolumePaneHeight, ratio) : 0,
    oscillator: names.length > 0 ? blend(CompactOscillatorHeight, OscillatorPaneHeight, ratio) : 0
  };
  const totalWeight = weights.price + weights.volume + names.length * weights.oscillator;
  let volumeHeight = weights.volume;
  let oscillatorHeight = weights.oscillator;
  if (wanted < compact && totalWeight > 0) {
    // Fit mode below the compact layout: every pane shrinks by the same factor, and price absorbs
    // the rounding so the heights still add up to the height the caller has.
    const scale = height / totalWeight;
    volumeHeight = Math.round(weights.volume * scale);
    oscillatorHeight = Math.round(weights.oscillator * scale);
  }
  const price = height - volumeHeight - names.length * oscillatorHeight;

  const panes = [{ role: 'price', family: null, title: PriceTitle, height: price, stretch: price }];
  if (hasVolume) {
    panes.push({
      role: 'volume', family: null, title: VolumeTitle, height: volumeHeight, stretch: volumeHeight
    });
  }
  for (const family of names) {
    panes.push({
      role: 'oscillator', family, title: family, height: oscillatorHeight, stretch: oscillatorHeight
    });
  }
  return { height, price, volume: volumeHeight, panes };
}

/**
 * The value scale each pane should use: price and volume keep the default margins of their role, and
 * every oscillator band gets the same breathing room above and below its line.
 * @param {{role: string}} pane pane entry from {@link panePlan}
 */
export function scaleMarginsFor(pane) {
  if (pane.role === 'volume') return { ...VolumeScaleMargins };
  if (pane.role === 'oscillator') return { ...OscillatorScaleMargins };
  return { ...PriceScaleMargins };
}
