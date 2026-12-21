const [port, appPort, scenario = 'desktop'] = process.argv.slice(2);
if (!port || !appPort || !['desktop', 'phone'].includes(scenario)) {
  throw new Error('usage: browser_driver.mjs <cdp-port> <streamlit-port> <desktop|phone>');
}
const width = scenario === 'phone' ? 400 : 1600;
const height = scenario === 'phone' ? 1200 : 1600;

const MONTHLY = 'Monthly returns';
const ANNUAL = 'Annual returns';

// Fixture expectations from test_browser.py FakeStudio. Rows start in producer
// calendar order (mid-series N/A stays in place); any Return sort must keep N/A
// strictly last in both directions and order numerically (9.00% before 10.00%).
const EXPECTED = {
  [MONTHLY]: {
    rowCount: 5,
    initial: { periods: ['2024-01', '2024-02', '2024-03', '2024-04', '2024-05'], returns: ['12.00%', 'N/A', '-5.00%', '10.00%', '9.00%'] },
    ascending: { periods: ['2024-03', '2024-05', '2024-04', '2024-01', '2024-02'], returns: ['-5.00%', '9.00%', '10.00%', '12.00%', 'N/A'] },
    descending: { periods: ['2024-01', '2024-04', '2024-05', '2024-03', '2024-02'], returns: ['12.00%', '10.00%', '9.00%', '-5.00%', 'N/A'] },
  },
  [ANNUAL]: {
    rowCount: 3,
    initial: { periods: ['2023', '2024', '2025'], returns: ['9.00%', '25.00%', 'N/A'] },
    ascending: { periods: ['2023', '2024', '2025'], returns: ['9.00%', '25.00%', 'N/A'] },
    descending: { periods: ['2024', '2023', '2025'], returns: ['25.00%', '9.00%', 'N/A'] },
  },
};

// Page-side helper: locate the same-origin srcdoc iframe holding a returns table.
const findFrameFn = `(label) => [...document.querySelectorAll('iframe')].find((frame) => {
  try {
    return frame.contentDocument && frame.contentDocument.querySelector('table[aria-label="' + label + '"]');
  } catch {
    return false;
  }
})`;

const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find((target) => target.type === 'page');
if (!page) throw new Error('Chromium has no page target');
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });

let id = 0;
const pending = new Map();
const errors = [];
socket.onmessage = ({ data }) => {
  const message = JSON.parse(data);
  if (message.id && pending.has(message.id)) {
    const { resolve, reject } = pending.get(message.id);
    pending.delete(message.id);
    if (message.error) reject(new Error(JSON.stringify(message.error))); else resolve(message.result);
  } else if (message.method === 'Runtime.exceptionThrown') {
    errors.push(JSON.stringify(message.params.exceptionDetails).slice(0, 500));
  } else if (message.method === 'Runtime.consoleAPICalled' && message.params.type === 'error') {
    errors.push(message.params.args.map((arg) => arg.value ?? arg.description ?? '').join(' ').slice(0, 500));
  } else if (message.method === 'Log.entryAdded' && message.params.entry.level === 'error' && message.params.entry.source !== 'network') {
    errors.push(message.params.entry.text.slice(0, 500));
  }
};
const send = (method, params = {}) => new Promise((resolve, reject) => {
  const requestId = ++id;
  pending.set(requestId, { resolve, reject });
  socket.send(JSON.stringify({ id: requestId, method, params }));
});
const evaluate = async (expression) => {
  const result = await send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
  return result.result.value;
};
const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
// Only navigation races (destroyed execution contexts / closed targets) are retried.
// Any other evaluation error is a genuine page or expression bug and fails immediately.
const RETRYABLE = /navigated or closed|Cannot find context|Execution context was destroyed|Target closed|session with given id not found/i;
const waitFor = async (expression, label) => {
  const until = Date.now() + 30000;
  let lastError = '';
  while (Date.now() < until) {
    try {
      if (await evaluate(expression)) return;
      lastError = '';
    } catch (error) {
      const message = String((error && error.message) || error);
      if (!RETRYABLE.test(message)) throw error;
      lastError = message;
    }
    await pause(100);
  }
  throw new Error(`timed out waiting for ${label}${lastError ? ` (last retryable error: ${lastError})` : ''}`);
};

const readTable = (label) => evaluate(`(() => {
  const findFrame = ${findFrameFn};
  const frame = findFrame(${JSON.stringify(label)});
  if (!frame) return null;
  const doc = frame.contentDocument;
  const table = doc.querySelector('table[aria-label="' + ${JSON.stringify(label)} + '"]');
  const headers = [...table.tHead.rows[0].cells].map((th) => ({
    text: th.querySelector('button').textContent.trim(),
    sort: th.getAttribute('aria-sort'),
  }));
  const rows = [...table.tBodies[0].rows].map((tr) => [...tr.cells].map((td) => td.textContent.trim()));
  return { headers, rows };
})()`);

const assertOrder = (table, expected, context, naLast) => {
  const periods = table.rows.map((row) => row[0]);
  const returns = table.rows.map((row) => row[1]);
  if (JSON.stringify(periods) !== JSON.stringify(expected.periods)) {
    throw new Error(`${context}: period order ${JSON.stringify(periods)} != expected ${JSON.stringify(expected.periods)}`);
  }
  if (JSON.stringify(returns) !== JSON.stringify(expected.returns)) {
    throw new Error(`${context}: return order ${JSON.stringify(returns)} != expected ${JSON.stringify(expected.returns)}`);
  }
  if (naLast && (returns[returns.length - 1] !== 'N/A' || returns.slice(0, -1).includes('N/A'))) {
    throw new Error(`${context}: N/A must be strictly last in both directions, got ${JSON.stringify(returns)}`);
  }
};

const assertAriaSort = (table, expectedSort, context) => {
  const active = table.headers.filter((header) => header.sort !== null);
  if (expectedSort === null) {
    if (active.length !== 0) throw new Error(`${context}: expected no aria-sort initially, got ${JSON.stringify(active)}`);
    return;
  }
  if (active.length !== 1 || active[0].text !== 'Return' || active[0].sort !== expectedSort) {
    throw new Error(`${context}: expected only the Return header with aria-sort="${expectedSort}", got ${JSON.stringify(table.headers)}`);
  }
};

const headerButtonPoint = (label, column) => evaluate(`(() => {
  const findFrame = ${findFrameFn};
  const frame = findFrame(${JSON.stringify(label)});
  if (!frame) return null;
  const doc = frame.contentDocument;
  const table = doc.querySelector('table[aria-label="' + ${JSON.stringify(label)} + '"]');
  const th = [...table.tHead.rows[0].cells].find((cell) => cell.querySelector('button').textContent.trim() === ${JSON.stringify(column)});
  if (!th) return null;
  const button = th.querySelector('button');
  button.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  const frameRect = frame.getBoundingClientRect();
  const buttonRect = button.getBoundingClientRect();
  return { x: frameRect.left + buttonRect.left + buttonRect.width / 2, y: frameRect.top + buttonRect.top + buttonRect.height / 2 };
})()`);

const mouseClick = async (point, context) => {
  if (!point) throw new Error(`${context}: Return header button not found`);
  await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: point.x, y: point.y });
  await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: point.x, y: point.y, button: 'left', buttons: 1, clickCount: 1 });
  await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: point.x, y: point.y, button: 'left', buttons: 0, clickCount: 1 });
  await pause(200);
};

const focusHeaderButton = (label, column) => evaluate(`(() => {
  const findFrame = ${findFrameFn};
  const frame = findFrame(${JSON.stringify(label)});
  if (!frame) return false;
  const doc = frame.contentDocument;
  const table = doc.querySelector('table[aria-label="' + ${JSON.stringify(label)} + '"]');
  const th = [...table.tHead.rows[0].cells].find((cell) => cell.querySelector('button').textContent.trim() === ${JSON.stringify(column)});
  if (!th) return false;
  const button = th.querySelector('button');
  button.focus();
  return doc.activeElement === button;
})()`);

// Enter activates a focused button through the char path (keyDown with text),
// Space activates on keyUp; rawKeyDown alone never triggers native activation.
const pressKey = async (key, code, virtualKey, text) => {
  const down = { type: text ? 'keyDown' : 'rawKeyDown', key, code, windowsVirtualKeyCode: virtualKey, nativeVirtualKeyCode: virtualKey };
  if (text) { down.text = text; down.unmodifiedText = text; }
  await send('Input.dispatchKeyEvent', down);
  await send('Input.dispatchKeyEvent', { type: 'keyUp', key, code, windowsVirtualKeyCode: virtualKey, nativeVirtualKeyCode: virtualKey });
  await pause(200);
};

const sortSuite = async (label) => {
  const expected = EXPECTED[label];
  await mouseClick(await headerButtonPoint(label, 'Return'), `${label} mouse click 1`);
  let table = await readTable(label);
  if (!table) throw new Error(`${label}: table vanished after mouse click`);
  assertAriaSort(table, 'ascending', `${label} after first mouse click`);
  assertOrder(table, expected.ascending, `${label} mouse ascending`, true);
  if (label === MONTHLY) {
    const returns = table.rows.map((row) => row[1]);
    if (!(returns.indexOf('9.00%') > -1 && returns.indexOf('9.00%') < returns.indexOf('10.00%'))) {
      throw new Error(`${label}: numeric ordering broken, 9.00% must sort before 10.00%: ${JSON.stringify(returns)}`);
    }
  }
  await mouseClick(await headerButtonPoint(label, 'Return'), `${label} mouse click 2`);
  table = await readTable(label);
  assertAriaSort(table, 'descending', `${label} after second mouse click`);
  assertOrder(table, expected.descending, `${label} mouse descending`, true);
  if (!(await focusHeaderButton(label, 'Return'))) throw new Error(`${label}: could not focus the Return header button`);
  await send('Page.bringToFront');
  await pressKey('Enter', 'Enter', 13, '\r');
  table = await readTable(label);
  assertAriaSort(table, 'ascending', `${label} after keyboard Enter`);
  assertOrder(table, expected.ascending, `${label} keyboard Enter ascending`, true);
  await pressKey(' ', 'Space', 32, ' ');
  table = await readTable(label);
  assertAriaSort(table, 'descending', `${label} after keyboard Space`);
  assertOrder(table, expected.descending, `${label} keyboard Space descending`, true);
};

try {
  // Enable domains BEFORE navigating so early load-time console/page errors are captured.
  await send('Page.enable');
  await send('Runtime.enable');
  await send('Log.enable');
  await send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: scenario === 'phone' });
  await send('Page.navigate', { url: `http://127.0.0.1:${appPort}/` });
  await send('Page.bringToFront');

  await waitFor(`(() => {
    if (!document.body) return false;
    const text = document.body.innerText;
    if (!text.includes('Monthly returns') || !text.includes('Annual returns') || !text.includes('America/New_York')) return false;
    const findFrame = ${findFrameFn};
    return [${JSON.stringify(MONTHLY)}, ${JSON.stringify(ANNUAL)}].every((label) => {
      const frame = findFrame(label);
      if (!frame) return false;
      const table = frame.contentDocument.querySelector('table[aria-label="' + label + '"]');
      return table && table.tBodies[0].rows.length > 0;
    });
  })()`, 'returns sections with iframe tables');

  // Initial render: real DOM inside each component iframe, producer calendar order,
  // real N/A / percentage cell text (never None), annual YYYY labels, no aria-sort yet.
  for (const label of [MONTHLY, ANNUAL]) {
    const table = await readTable(label);
    if (!table) throw new Error(`${label}: table not found inside its iframe`);
    const expected = EXPECTED[label];
    if (table.rows.length !== expected.rowCount) {
      throw new Error(`${label}: expected ${expected.rowCount} rows, got ${table.rows.length}`);
    }
    assertAriaSort(table, null, `${label} initial render`);
    assertOrder(table, expected.initial, `${label} initial render (producer calendar order)`, false);
    const cells = table.rows.flat();
    if (cells.includes('None')) throw new Error(`${label}: null return rendered as None: ${JSON.stringify(cells)}`);
    if (!cells.includes('N/A')) throw new Error(`${label}: expected real N/A cell text, got ${JSON.stringify(cells)}`);
  }
  const monthlyCells = (await readTable(MONTHLY)).rows.flat();
  for (const text of ['12.00%', '-5.00%', '10.00%', '9.00%']) {
    if (!monthlyCells.includes(text)) throw new Error(`${MONTHLY}: missing real cell text ${text}: ${JSON.stringify(monthlyCells)}`);
  }
  const annualTable = await readTable(ANNUAL);
  if (annualTable.rows.some((row) => /^\d{4}-\d{2}$/.test(row[0]))) {
    throw new Error(`${ANNUAL}: annual period labels must be YYYY, not YYYY-MM: ${JSON.stringify(annualTable.rows.map((row) => row[0]))}`);
  }
  if (!annualTable.rows.flat().includes('25.00%')) throw new Error(`${ANNUAL}: missing 25.00% cell text`);

  // Scroll containment at this viewport: 0px document/body horizontal overflow,
  // each wide table contained by its own scrollable wrapper, rows not clipped.
  const layout = await evaluate(`(() => {
    const findFrame = ${findFrameFn};
    const frames = [${JSON.stringify(MONTHLY)}, ${JSON.stringify(ANNUAL)}].map((label) => {
      const frame = findFrame(label);
      if (!frame) return { label, missing: true };
      const rect = frame.getBoundingClientRect();
      const doc = frame.contentDocument;
      const table = doc.querySelector('table[aria-label="' + label + '"]');
      const wrapper = doc.querySelector('.table-scroll');
      const rows = [...table.tBodies[0].rows];
      return {
        label,
        rect: { x: rect.x, right: rect.right, width: rect.width },
        docScrollWidth: doc.documentElement.scrollWidth,
        docClientWidth: doc.documentElement.clientWidth,
        bodyScrollWidth: doc.body.scrollWidth,
        wrapperClientWidth: wrapper.clientWidth,
        wrapperScrollWidth: wrapper.scrollWidth,
        wrapperOverflowX: getComputedStyle(wrapper).overflowX,
        rowCount: rows.length,
        minRowHeight: Math.min(...rows.map((tr) => tr.getBoundingClientRect().height)),
        lastRowBottom: rows[rows.length - 1].getBoundingClientRect().bottom,
        innerHeight: doc.documentElement.clientHeight,
      };
    });
    return {
      innerWidth,
      docScrollWidth: document.documentElement.scrollWidth,
      bodyScrollWidth: document.body.scrollWidth,
      frames,
    };
  })()`);
  if (layout.innerWidth !== width) throw new Error(`viewport width ${layout.innerWidth} != expected ${width}`);
  if (layout.docScrollWidth > width || layout.bodyScrollWidth > width) {
    throw new Error(`document horizontal overflow at ${width}px: docScrollWidth=${layout.docScrollWidth} bodyScrollWidth=${layout.bodyScrollWidth}`);
  }
  for (const frame of layout.frames) {
    if (frame.missing) throw new Error(`${frame.label}: iframe missing during layout check`);
    const expected = EXPECTED[frame.label];
    if (frame.rect.x < -1 || frame.rect.right > width + 1) {
      throw new Error(`${frame.label}: iframe escapes the ${width}px viewport horizontally: ${JSON.stringify(frame.rect)}`);
    }
    if (frame.docScrollWidth > frame.docClientWidth + 1 || frame.bodyScrollWidth > frame.docClientWidth + 1) {
      throw new Error(`${frame.label}: table overflows its iframe document instead of scrolling inside the wrapper: ${JSON.stringify(frame)}`);
    }
    if (frame.wrapperOverflowX !== 'auto') throw new Error(`${frame.label}: wrapper overflow-x is ${frame.wrapperOverflowX}, expected auto`);
    if (frame.rowCount !== expected.rowCount) throw new Error(`${frame.label}: row count ${frame.rowCount} != ${expected.rowCount}`);
    if (!(frame.minRowHeight > 0)) throw new Error(`${frame.label}: rows have no rendered height`);
    if (frame.lastRowBottom > frame.innerHeight + 1) {
      throw new Error(`${frame.label}: rows clipped by iframe height (lastRowBottom=${frame.lastRowBottom} > innerHeight=${frame.innerHeight})`);
    }
    if (scenario === 'phone' && frame.label === MONTHLY && frame.wrapperScrollWidth <= frame.wrapperClientWidth) {
      throw new Error(`${frame.label}: wide table does not scroll inside its wrapper at ${width}px (scrollWidth=${frame.wrapperScrollWidth} <= clientWidth=${frame.wrapperClientWidth})`);
    }
  }

  // Visible rows: scroll each returns iframe into view and confirm every row is
  // genuinely rendered inside the viewport at this width (phone included).
  for (const label of [MONTHLY, ANNUAL]) {
    const scrolled = await evaluate(`(() => {
      const findFrame = ${findFrameFn};
      const frame = findFrame(${JSON.stringify(label)});
      if (!frame) return false;
      frame.scrollIntoView({ block: 'center' });
      return true;
    })()`);
    if (!scrolled) throw new Error(`${label}: iframe missing for visibility check`);
    await pause(250);
    const vis = await evaluate(`(() => {
      const findFrame = ${findFrameFn};
      const frame = findFrame(${JSON.stringify(label)});
      const rect = frame.getBoundingClientRect();
      const doc = frame.contentDocument;
      const rows = [...doc.querySelector('table[aria-label="' + ${JSON.stringify(label)} + '"]').tBodies[0].rows];
      const visible = rows.filter((tr) => {
        const r = tr.getBoundingClientRect();
        return r.height > 0 && r.bottom > 0 && r.top < doc.documentElement.clientHeight;
      }).length;
      return {
        top: rect.top, bottom: rect.bottom, viewportHeight: innerHeight,
        visible, total: rows.length,
        first: rows[0].cells[0].textContent.trim(),
        last: rows[rows.length - 1].cells[0].textContent.trim(),
      };
    })()`);
    if (vis.top < -1 || vis.bottom > vis.viewportHeight + 1) {
      throw new Error(`${label}: iframe not fully visible after scrollIntoView at ${width}px: ${JSON.stringify(vis)}`);
    }
    if (vis.visible !== vis.total) {
      throw new Error(`${label}: only ${vis.visible}/${vis.total} rows visible inside the iframe at ${width}px: ${JSON.stringify(vis)}`);
    }
  }

  // Sorting on the Return column inside the iframe DOM: mouse clicks and keyboard
  // Enter/Space, exact row order, aria-sort on the active column only, N/A last both ways.
  await sortSuite(MONTHLY);
  await sortSuite(ANNUAL);

  if (errors.length) throw new Error(`browser console/page errors: ${errors.join(' | ')}`);
  console.log(`Chromium ${scenario} ${width}px OK: returns iframes queried as real DOM (N/A, 12.00%, -5.00%, 10.00%, 9.00%, 25.00% cell text, never None; annual labels 2023/2024/2025; producer calendar order initially with mid-series N/A in place); Return sorting verified via mouse click and keyboard Enter/Space with aria-sort ascending/descending on the active column only, exact row order, N/A strictly last in both directions, 9.00% numerically before 10.00%; 0px document/body horizontal overflow, wide table scrolls inside its .table-scroll wrapper, all rows visible when scrolled into view; no console/page errors.`);
} finally {
  socket.close();
}
