const { test, expect } = require('@playwright/test');

const mouse = { id: 'darkstar', name: 'Corsair Darkstar Wireless', level: 29, kind: 'mouse' };
const phone = { name: 'This phone', level: 100, kind: 'phone', charging: true };

async function showBatteries(page, devices, w, h, options = {}) {
  await page.setViewportSize({ width: 800, height: 360 });
  await page.goto('/panel/style.css');
  await page.evaluate(() => localStorage.clear());
  await page.goto('/panel/');
  await page.evaluate(async ({ devices, w, h, options }) => {
    const demoFetch = window.fetch;
    window.batteryDevices = devices;
    window.fetch = (url, init) => {
      const request = new URL(url, location.href);
      if (!request.pathname.endsWith('/api/batteries')) return demoFetch(url, init);
      if ((request.searchParams.get('individual') === 'true') !== (options.layout === 'single')) return Promise.resolve(Response.json({ devices: [] }));
      return Promise.resolve(Response.json({ devices: window.batteryDevices }));
    };
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'battery-layout', title: 'Batteries', widgets: [
        { id: 'batteries', type: 'batteries', x: 0, y: 0, w, h, options: { phone: false, ...options } },
      ] }],
    }));
    await (await import('/panel/main.js')).loadConfig();
  }, { devices, w, h, options });
  const widget = page.locator('.w-batteries');
  await expect(widget.locator('.bt-row')).toHaveCount(options.layout === 'single' ? 0 : devices.length);
  return widget;
}

test('an empty first battery response replaces the loading message when the phone is hidden', async ({ page }) => {
  const widget = await showBatteries(page, [], 4, 2);
  await expect(widget.locator('.bt-list')).toHaveText('No wireless devices report a battery level');
});

test('battery bars share their width and leave a small gap before the charging reading', async ({ page }) => {
  const widget = await showBatteries(page, [mouse, phone], 4, 2);
  const rows = widget.locator('.bt-row');
  const bars = widget.locator('.bt-bar');
  const bounds = await bars.evaluateAll(elements => elements.map(bar => {
    const rect = bar.getBoundingClientRect();
    return { left: rect.left, right: rect.right, width: rect.width };
  }));
  expect(bounds[0]).toEqual(bounds[1]);
  expect(bounds[1].width).toBeGreaterThan((await widget.locator('.bt-list').boundingBox()).width * 0.3);
  const charging = rows.nth(1).locator('.bt-pct');
  await expect(charging).toHaveText('100%');
  const bolt = charging.locator('svg');
  await expect(bolt).toBeInViewport({ ratio: 1 });
  const gap = (await bolt.boundingBox()).x - bounds[1].right;
  expect(gap).toBeGreaterThan(0);
  expect(gap).toBeLessThanOrEqual(12);

  await page.evaluate(() => { document.documentElement.dir = 'rtl'; });
  const rtlBolt = await bolt.boundingBox();
  const rtlGap = (await bars.nth(1).boundingBox()).x - (rtlBolt.x + rtlBolt.width);
  expect(rtlGap).toBeGreaterThan(0);
  expect(rtlGap).toBeLessThanOrEqual(12);

  const unplugged = await showBatteries(page, [mouse], 4, 2);
  await expect(unplugged.locator('.bt-pct svg')).toHaveCount(0);
  expect((await unplugged.locator('.bt-bar').boundingBox()).width).toBeGreaterThan(bounds[0].width);
});

test('a one-row battery tile shows a complete reading and scrolls to other devices', async ({ page }) => {
  const widget = await showBatteries(page, [phone, mouse, { name: 'Keyboard', level: 81, kind: 'keyboard' }], 3, 1);
  const rows = widget.locator('.bt-row');
  await expect(widget.locator('.w-title')).toBeInViewport({ ratio: 1 });
  await expect(rows.first()).toBeInViewport({ ratio: 1 });
  await expect(rows.first().locator('.bt-pct')).toHaveText('100%');
  await expect(rows.last()).not.toBeInViewport();
  const list = widget.locator('.bt-list');
  await expect(list).toHaveCSS('touch-action', 'pan-x pan-y');
  await list.hover();
  await page.mouse.wheel(0, 120);
  // The browser can round the maximum scroll offset to a whole CSS pixel.
  await expect.poll(() => rows.last().evaluate(row => {
    const { top, bottom } = row.getBoundingClientRect();
    const scrollport = row.parentElement.getBoundingClientRect();
    return Math.max(scrollport.top - top, bottom - scrollport.bottom);
  })).toBeLessThanOrEqual(1);
  await expect(rows.last().locator('.bt-pct')).toHaveText('81%');
});

test('a 2×2 gauge follows the selected device across sleep and reconnect', async ({ page }) => {
  const other = { ...mouse, id: 'keyboard', kind: 'keyboard', level: 79 };
  const options = { layout: 'single', device: { id: mouse.id, name: mouse.name, kind: mouse.kind } };
  const widget = await showBatteries(page, [other, { ...mouse, level: 100, charging: true }], 2, 2, options);
  const pct = widget.locator('.bt-pct');
  await expect(pct).toHaveText('100%');
  const dial = await widget.locator('.g-dial').boundingBox();
  const reading = await pct.boundingBox();
  // The inner edge of the stroke is at 37.5% of the diameter.
  expect(Math.hypot(reading.width / 2, reading.y + reading.height - dial.y - dial.height / 2)).toBeLessThan(dial.height * 0.375);
  await expect(pct.locator('svg')).toBeInViewport({ ratio: 1 });
  await expect(widget.locator('.bt-name')).toHaveText(mouse.name);
  await expect(widget.locator('.bt-picture svg')).toBeVisible();
  await expect(widget.locator('.g-dial')).toBeInViewport({ ratio: 1 });
  await expect(widget.locator('.bt-name')).toBeInViewport({ ratio: 1 });
  const update = devices => page.evaluate(devices => {
    window.batteryDevices = devices;
    const now = Date.now() + 21_000;
    Date.now = () => now;
  }, devices);
  await update([other]);
  await expect(pct).toHaveText('—');
  await expect(pct.locator('svg')).toHaveCount(0);
  await expect(widget.locator('.bt-name')).toHaveText(mouse.name);
  await update([{ ...mouse, level: 12 }]);
  await expect(pct).toHaveText('12%');
  await expect(widget.locator('.g-dial .fg')).toHaveCSS('stroke', 'rgb(239, 68, 68)');
  await update([mouse, { ...mouse, level: 87 }]);
  await expect(pct).toHaveText('—');
});

test('a sleeping mouse never picks up the reading of another mouse of the same model', async ({ page }) => {
  const device = { id: 'mouse-a', name: mouse.name, kind: mouse.kind };
  const other = { ...mouse, id: 'mouse-b', level: 87 };
  const widget = await showBatteries(page, [other, { ...mouse, id: device.id }], 2, 2, { layout: 'single', device });
  const pct = widget.locator('.bt-pct');
  await expect(pct).toHaveText('29%');
  await page.evaluate(other => {
    window.batteryDevices = [other];
    const now = Date.now() + 21_000;
    Date.now = () => now;
  }, other);
  await expect(pct).toHaveText('—');
  await expect(widget.locator('.bt-name')).toHaveText(mouse.name);
});

test('the single phone gauge reads the panel battery even if the list hides it', async ({ page }) => {
  await page.addInitScript(() => {
    window.Android = { transport: () => 'usb', battery: () => JSON.stringify({ level: 63, plugged: true }) };
  });
  const widget = await showBatteries(page, [mouse], 2, 2, { layout: 'single', device: 'phone' });
  await expect(widget.locator('.bt-name')).toHaveText('This phone');
  await expect(widget.locator('.bt-pct')).toHaveText('63%');
  await expect(widget.locator('.bt-pct svg')).toBeVisible();
});

test('a battery picture loads inside the gauge and a missing picture keeps the device icon', async ({ page }) => {
  const options = { layout: 'single', device: { id: mouse.id, name: mouse.name, kind: mouse.kind }, picture: 'a'.repeat(64) };
  await page.route('**/shortcuts/icon?output=true&id=' + options.picture, route => route.fulfill({
    contentType: 'image/svg+xml', body: '<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"></svg>',
  }));
  const widget = await showBatteries(page, [mouse], 2, 2, options);
  await expect(widget.locator('.bt-picture img')).toBeVisible();
  await expect(widget.locator('.bt-pct')).toHaveText('29%');
  await page.route('**/shortcuts/icon?output=true&id=' + 'b'.repeat(64), route => route.fulfill({ status: 404 }));
  const failed = page.waitForResponse(response => response.url().endsWith('b'.repeat(64)) && response.status() === 404);
  const missing = await showBatteries(page, [mouse], 2, 2, { ...options, picture: 'b'.repeat(64) });
  await failed;
  await expect(missing.locator('.bt-picture svg')).toBeVisible();
  await expect(missing.locator('.bt-pct')).toHaveText('29%');
});

async function batteryEditor(page) {
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg && widgetDef('batteries'));
  await page.evaluate(() => {
    const original = window.fetch;
    window.fetch = (url, init) => url === '/api/settings/output-icon?battery=true'
      ? Promise.resolve(Response.json({ id: 'a'.repeat(64) })) : original(url, init);
    const p = curPage();
    p.widgets.push({ id: 'batteries', type: 'batteries', x: 0, y: 0, w: 2, h: 2, options: {} });
    selWidget = p.widgets.length - 1;
    renderInspector();
  });
  const probe = page.locator('#inspector');
  const devices = probe.locator('[data-inspector-field="option:device"] select');
  const layouts = probe.locator('[data-inspector-field="option:layout"] select');
  await expect(layouts).toHaveValue('list');
  await expect(devices).toHaveCount(0);
  await layouts.selectOption('single');
  return { probe, devices };
}

test('Settings distinguishes identical models and restores the saved device after it disappears', async ({ page }) => {
  const { devices } = await batteryEditor(page);
  await page.evaluate(() => {
    const original = window.fetch;
    const mouse = { name: 'Desk mouse', kind: 'mouse' };
    window.fetch = (url, init) => url === '/api/batteries?individual=true' ? Promise.resolve(Response.json({ devices: [
      { ...mouse, id: 'device-one', level: 21 }, { ...mouse, id: 'device-two', level: 88 },
    ] })) : original(url, init);
  });
  await page.locator('#inspector').getByRole('button', { name: 'Refresh' }).click();
  const choices = devices.locator('option').filter({ hasText: 'Desk mouse' });
  await expect(choices).toHaveCount(2);
  await expect(choices.first()).toContainText('21%');
  await devices.selectOption('device-two');
  const saved = await page.evaluate(() => {
    const selected = curPage().widgets[selWidget].options.device;
    seenBatteries.clear();
    const original = window.fetch;
    window.fetch = (url, init) => url === '/api/batteries?individual=true' ? Promise.resolve(Response.json({ devices: [
      { name: 'Desk mouse', kind: 'mouse', id: 'device-one', level: 21 },
    ] })) : original(url, init);
    renderInspector();
    return selected;
  });
  expect(saved).toEqual({ name: 'Desk mouse', kind: 'mouse', id: 'device-two' });
  await expect(devices).toHaveValue('device-two');
  await expect(devices.locator('option:checked')).toContainText('Unavailable');
});

test('Settings waits for the first complete battery scan before marking a saved device unavailable', async ({ page }) => {
  const { probe, devices } = await batteryEditor(page);
  await devices.selectOption({ label: 'MX Master 3S' });
  await page.evaluate(() => {
    seenBatteries.clear();
    const original = window.fetch;
    window.batteryScan = { scanned: false, devices: [] };
    window.fetch = (url, init) => url === '/api/batteries?individual=true'
      ? Promise.resolve(Response.json(window.batteryScan)) : original(url, init);
    renderInspector();
  });
  const refresh = probe.getByRole('button', { name: 'Refresh' });
  const saved = devices.locator('option:checked');
  await expect(refresh).toBeEnabled();
  await expect(saved).toHaveText('MX Master 3S');
  await page.evaluate(device => { window.batteryScan.devices = [device]; }, mouse);
  await refresh.click();
  await expect(devices.locator('option')).toContainText([mouse.name]);
  await expect(saved).toHaveText('MX Master 3S');
  // When the scan completes, the open editor updates without another click.
  await page.evaluate(() => { window.batteryScan = { scanned: true, devices: [] }; });
  await expect(saved).toContainText(/MX Master 3S.*Unavailable/);
});

test('Settings keeps checking while receiver discovery spans multiple battery polls', async ({ page }) => {
  await page.clock.install();
  const { probe, devices } = await batteryEditor(page);
  await devices.selectOption({ label: 'MX Master 3S' });
  await page.evaluate(() => {
    const original = window.fetch;
    const started = Date.now();
    window.fetch = (url, init) => url === '/api/batteries?individual=true'
      ? Promise.resolve(Response.json({ scanned: Date.now() - started >= 40000, devices: [] })) : original(url, init);
  });
  const refresh = probe.getByRole('button', { name: 'Refresh' });
  await refresh.click();
  await expect(refresh).toBeEnabled();
  await page.clock.runFor(25000);
  await expect(devices.locator('option:checked')).toHaveText('MX Master 3S');
  await page.clock.runFor(21000);
  await expect(devices.locator('option:checked')).toContainText(/MX Master 3S.*Unavailable/);
});

test('anonymous readings stay in the list but cannot be mistaken for a saved device', async ({ page }) => {
  const anonymous = { ...mouse, id: null };
  const list = await showBatteries(page, [anonymous, { ...anonymous, level: 87 }], 4, 2);
  await expect(list.locator('.bt-pct')).toHaveText(['29%', '87%']);
  const widget = await showBatteries(page, [anonymous], 2, 2, {
    layout: 'single', device: { id: 'missing', kind: mouse.kind, name: mouse.name },
  });
  await expect(widget.locator('.bt-pct')).toHaveText('—');

  const { probe, devices } = await batteryEditor(page);
  await page.evaluate(device => {
    const original = window.fetch;
    window.fetch = (url, init) => url === '/api/batteries?individual=true'
      ? Promise.resolve(Response.json({ devices: [device, { ...device, level: 87 }] })) : original(url, init);
  }, anonymous);
  await probe.getByRole('button', { name: 'Refresh' }).click();
  await expect(devices.locator('option:disabled').filter({ hasText: mouse.name })).toHaveCount(2);
  await expect(devices).toHaveValue('');
});

test('battery settings keep a sleeping device selected and store only the uploaded picture id', async ({ page }) => {
  const { probe, devices } = await batteryEditor(page);
  await expect(devices.locator('option')).toContainText(['This phone', 'MX Master 3S']);
  await devices.selectOption({ label: 'MX Master 3S' });
  await page.evaluate(() => {
    const original = window.fetch;
    let attempt = 0;
    window.fetch = async (url, init) => {
      if (url !== '/api/batteries?individual=true') return original(url, init);
      if (++attempt === 1) return new Response(null, { status: 503 });
      if (attempt === 2) throw new Error('Offline');
      return Response.json({ devices: [] });
    };
  });
  const refresh = probe.getByRole('button', { name: 'Refresh' });
  for (let i = 0; i < 2; i++) {
    await refresh.click();
    await expect(refresh).toBeEnabled();
    await expect(devices.locator('option:checked')).toHaveText('MX Master 3S');
  }
  await refresh.click();
  await expect(devices.locator('option:checked')).toContainText(/MX Master 3S.*Unavailable/);
  await probe.getByRole('button', { name: 'Device picture' }).click();
  await probe.locator('input[type=file]').setInputFiles({
    name: 'mouse.svg', mimeType: 'image/svg+xml', buffer: Buffer.from('<svg xmlns="http://www.w3.org/2000/svg"></svg>'),
  });
  await expect(probe.locator('.output-device img')).toHaveAttribute('src', /^blob:/);
  expect(await page.evaluate(() => curPage().widgets[selWidget].options)).toMatchObject({ layout: 'single', device: { kind: 'mouse', name: 'MX Master 3S' }, picture: 'a'.repeat(64) });
});
