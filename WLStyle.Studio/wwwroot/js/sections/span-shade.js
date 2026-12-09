// A translucent band over one time span, drawn inside the pane of the series it is attached to.
//
// A series primitive in the chart library's v5 sense: it renders in the series' own pane, and it
// asks for a repaint whenever the visible range changes so panning keeps the band on its bars. Times
// are UTC seconds, the same unit every plotted point uses.

/**
 * @param {{fill?: string, edge?: string}} [options] colours of the band and of its leading edge
 * @returns {object} primitive with `attach(surface)` and `setSpan(span)`, shaped for `attachPrimitive`
 */
export function createSpanShade({ fill = 'rgba(245, 196, 81, 0.16)', edge = 'rgba(245, 196, 81, 0.65)' } = {}) {
  let chart = null;
  let series = null;
  let requestUpdate = null;
  let span = null;
  let subscribedScale = null;

  function paneHeight() {
    const pane = series && typeof series.getPane === 'function' ? series.getPane() : null;
    const height = pane && typeof pane.getHeight === 'function' ? pane.getHeight() : 0;
    return Number.isFinite(height) && height > 0 ? height : 0;
  }

  const paneView = {
    zOrder: () => 'bottom',
    renderer: () => ({
      draw(target) {
        if (!span || !chart || !series) return;
        const scale = chart.timeScale();
        const left = scale.timeToCoordinate(span.from);
        const right = scale.timeToCoordinate(span.to);
        if (left === null || right === null) return;
        const height = paneHeight();
        if (height === 0) return;
        target.useBitmapCoordinateSpace((scope) => {
          const context = scope.context;
          const x = Math.round(Math.min(left, right) * scope.horizontalPixelRatio);
          const width = Math.max(1, Math.round(Math.abs(right - left) * scope.horizontalPixelRatio));
          const full = Math.round(height * scope.verticalPixelRatio);
          context.fillStyle = fill;
          context.fillRect(x, 0, width, full);
          context.fillStyle = edge;
          context.fillRect(x, 0, Math.max(1, Math.round(scope.horizontalPixelRatio)), full);
        });
      }
    })
  };

  function onRangeChange() {
    if (typeof requestUpdate === 'function') requestUpdate();
  }

  return {
    paneViews: () => [paneView],
    attached(param) {
      chart = param && param.chart ? param.chart : null;
      series = param && param.series ? param.series : null;
      requestUpdate = param && typeof param.requestUpdate === 'function' ? param.requestUpdate : null;
      const scale = chart && typeof chart.timeScale === 'function' ? chart.timeScale() : null;
      if (scale && typeof scale.subscribeVisibleLogicalRangeChange === 'function') {
        scale.subscribeVisibleLogicalRangeChange(onRangeChange);
        subscribedScale = scale;
      }
    },
    detached() {
      // The library's subscribe returns nothing; the matching unsubscribe takes the handler back.
      if (subscribedScale && typeof subscribedScale.unsubscribeVisibleLogicalRangeChange === 'function') {
        subscribedScale.unsubscribeVisibleLogicalRangeChange(onRangeChange);
      }
      subscribedScale = null;
      chart = null;
      series = null;
      requestUpdate = null;
    },
    updateAllViews() {},
    /**
     * Shows the band over `{from, to}` in UTC seconds, or removes it with `null`.
     * @param {{from: number, to: number}|null} next
     */
    setSpan(next) {
      const usable = next && Number.isFinite(next.from) && Number.isFinite(next.to);
      span = usable ? { from: next.from, to: Math.max(next.from, next.to) } : null;
      if (typeof requestUpdate === 'function') requestUpdate();
    }
  };
}
