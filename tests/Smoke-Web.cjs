// 需要 Node.js、Playwright 和本机 Chrome。可用 NODE_PATH 指向已安装的 node_modules。
// node tests/Smoke-Web.cjs publish/win-x64-v1.3.9 [截图目录]。RC_CARDS_ONLY=1 只测视图和断联，RC_LOGIN_ONLY=1 只测移动端登录。
"use strict";

const assert = require("node:assert/strict");
const { spawn } = require("node:child_process");
const { randomUUID } = require("node:crypto");
const { once } = require("node:events");
const net = require("node:net");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { chromium } = require("playwright");

const [publishDirectory, screenshotDirectory] = process.argv.slice(2);
assert(publishDirectory, "请指定发布目录");
const exe = fs.realpathSync(path.resolve(publishDirectory, "ReaderCollector.Host.exe"));
const tempRoot = fs.realpathSync(os.tmpdir());
if (screenshotDirectory) fs.mkdirSync(screenshotDirectory, { recursive: true });

// 每种屏幕尺寸使用独立的全新数据库。禁止继承现场配置、SQL 连接和监听地址。
async function withHost(run) {
  const work = fs.mkdtempSync(path.join(tempRoot, "ReaderCollector-Web-"));
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) =>
    !/^(Collector|SqlServerSink|Kestrel|ASPNETCORE_|DOTNET_|Logging|Urls)/i.test(key)));
  let host, streamError;
  try {
    host = spawn(exe, [
      "--urls=http://127.0.0.1:0", "--SqlServerSink:Enabled=false",
      // 模拟升级前用秒设置的时间窗，验证分钟显示及无损回写。
      "--Collector:IngestDedupWindowSeconds=47", "--SqlServerSink:DedupWindowSeconds=17",
      `--Collector:BaseDirectory=${work}`, "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information"
    ], { cwd: work, env, windowsHide: true, stdio: ["ignore", "pipe", "inherit"] });
    const baseURL = await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("等待本机 Host 启动超时")), 20000);
      host.once("error", reject);
      host.once("exit", code => {
        clearTimeout(timer);
        reject(new Error(`Host 提前退出，退出码 ${code}`));
      });
      let output = "";
      host.stdout.setEncoding("utf8").on("data", chunk => {
        const combined = output + chunk;
        streamError ??= combined.match(/Kestrel\[13\]|RealtimeLogBroadcaster[^\n]*DisposeAsync/)?.[0];
        output = combined.slice(-8192);
        const match = output.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)\s/);
        if (match) {
          clearTimeout(timer);
          resolve(match[1]);
        }
      });
    });
    await run(baseURL, work);
    assert.equal(streamError, undefined, "切换日志或退出时服务端出现未处理异常");
  } finally {
    if (host?.pid && host.exitCode === null && host.signalCode === null) {
      const stopped = new Promise(resolve => host.once("exit", resolve));
      host.kill();
      await stopped;
    }
    assert.equal(fs.realpathSync(work), work);
    assert.equal(path.dirname(work), tempRoot);
    assert(path.basename(work).startsWith("ReaderCollector-Web-"));
    fs.rmSync(work, { recursive: true, maxRetries: 5, retryDelay: 100 });
  }
}

// 用真实滚轮驱动正文，避免直接设置 scrollTop 掩盖外层容器被焦点带偏的问题。
async function wheelDeviceForm(page, down, overField = null) {
  const body = page.locator("#device-modal .modal-body");
  const { x, y, distance } = await body.evaluate(el => {
    const rect = el.getBoundingClientRect();
    const dialog = el.closest(".modal").getBoundingClientRect();
    return {
      x: rect.left + 7,
      y: (Math.max(dialog.top, rect.top) + Math.min(dialog.bottom, rect.bottom)) / 2,
      distance: el.scrollHeight + 100
    };
  });
  if (overField) await overField.hover();
  else await page.mouse.move(x, y);
  await page.mouse.wheel(0, down ? distance : -distance);
  // mouse.wheel 返回时合成线程可能尚未提交本帧滚动。等边界稳定再测量。
  await body.evaluate(async (el, down) => {
    let stable = 0;
    for (let frame = 0; frame < 45 && stable < 3; frame++) {
      await new Promise(requestAnimationFrame);
      const remaining = down ? el.scrollHeight - el.clientHeight - el.scrollTop : el.scrollTop;
      stable = remaining <= 1 ? stable + 1 : 0;
    }
  }, down);
}

async function checkMinutes(field, expectedSeconds) {
  const value = await field.inputValue();
  assert.match(value, /^\d+(?:\.\d{1,4})?$/, "分钟应为非负数，最多显示四位小数");
  assert.equal(Number(value), Number((expectedSeconds / 60).toFixed(4)), `${expectedSeconds} 秒换算为分钟后显示异常`);
}

async function checkDeviceScroll(page, mode, inspect, failures) {
  const viewport = page.viewportSize();
  const originalY = await page.evaluate(() => window.scrollY);
  const select = page.locator("#dev-dedup-mode");
  const minutes = page.locator("#dev-dedup-minutes");
  async function check(stage, edge, section) {
    const result = await page.locator("#device-modal").evaluate((backdrop, { edge, originalY, section }) => {
      const modal = backdrop.querySelector(".modal");
      const body = modal.querySelector(".modal-body");
      const dialog = modal.getBoundingClientRect();
      const area = body.getBoundingClientRect();
      const head = modal.querySelector(".modal-header").getBoundingClientRect();
      const foot = modal.querySelector(".modal-footer").getBoundingClientRect();
      const problems = [];
      function visible(selector, bounds) {
        const el = modal.querySelector(selector);
        const rect = el.getBoundingClientRect();
        const hit = document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
        if (!rect.width || !rect.height || rect.top < Math.max(0, bounds.top, dialog.top) - 1 ||
            rect.bottom > Math.min(innerHeight, bounds.bottom, dialog.bottom) + 1 ||
            !el.contains(hit)) problems.push(selector + " 被遮挡");
      }
      if (Math.abs(scrollY - originalY) > 1) problems.push("背景页面发生滚动");
      for (let node = body.parentElement; node && node !== document.body; node = node.parentElement) {
        if (Math.abs(node.scrollTop) > 1) problems.push(`${node.id || node.className}.scrollTop=${node.scrollTop}`);
        else if (node.scrollHeight > node.clientHeight + 1 && getComputedStyle(node).overflowY === "hidden") {
          problems.push(`${node.id || node.className} 隐藏滚动范围 ${node.scrollHeight - node.clientHeight}px`);
        }
      }
      if (Math.abs(head.top - dialog.top) > 2) problems.push("标题栏偏移");
      if (Math.abs(foot.bottom - dialog.bottom) > 2) problems.push(`底部留白 ${dialog.bottom - foot.bottom}px`);
      if (Math.abs(area.bottom - foot.top) > 2 || Math.abs(area.top - head.bottom) > 2) problems.push("正文与首尾栏错位");
      if (dialog.top < -1 || dialog.bottom > innerHeight + 1) problems.push("弹窗超出视口");
      visible("#device-modal-title", dialog);
      visible("#device-submit-btn", dialog);
      const max = body.scrollHeight - body.clientHeight;
      if (max <= 0 || !/auto|scroll/.test(getComputedStyle(body).overflowY)) problems.push("正文不能独立滚动");
      if (edge === "bottom" && max - body.scrollTop > 1) problems.push("滚轮未到底");
      if (edge === "top") {
        if (body.scrollTop > 1) problems.push("正文未回顶");
        visible(".form-section-title", area);
        visible('label[for="dev-id"]', area);
        visible("#dev-id", area);
      }
      if (edge === "focus") {
        visible("#dev-dedup-minutes", area);
        visible("#dev-dedup-hint", area);
      }
      if (section) visible(`#${section} .form-section-title`, area);
      return { problems, height: innerHeight, scrollTop: body.scrollTop, max };
    }, { edge, originalY, section });
    if (result.problems.length) {
      const detail = `${viewport.width}×${result.height} ${mode} ${stage} 正文 ${result.scrollTop}/${result.max} ${result.problems.join("，")}`;
      failures.push(detail);
      console.error(detail);
    }
  }

  await wheelDeviceForm(page, true);
  await check("滚到底部", "bottom");
  if (await select.inputValue() === "custom") await select.selectOption("global");
  await select.selectOption("custom");
  await minutes.fill("0.5");
  await page.locator("#dev-dedup-minutes:focus").waitFor();
  await check("聚焦自定义分钟数", "focus");
  if (mode === "add") await inspect("device-bottom");
  await wheelDeviceForm(page, false, minutes);
  await check("指针停在分钟框时向上滚动", "top");
  await checkMinutes(minutes, 30);
  await inspect(`scroll-${mode}-top`);

  // 交错跳转，验证目标标题落在正文可视区内，末尾分区无需贴顶。
  const body = page.locator("#device-modal .modal-body");
  for (const section of ["device-rules", "device-network", "device-basic", "device-framing"]) {
    await page.locator(`#device-modal .section-nav button[aria-controls="${section}"]`).click();
    await body.evaluate(async el => {
      let last = el.scrollTop;
      let stable = 0;
      for (let frame = 0; frame < 90 && stable < 4; frame++) {
        await new Promise(requestAnimationFrame);
        stable = el.scrollTop === last ? stable + 1 : 0;
        last = el.scrollTop;
      }
    });
    await check(`跳转 ${section}`, "section", section);
    assert.equal(await page.locator("#device-modal .section-nav [aria-current]").getAttribute("aria-controls"), section);
  }
  await wheelDeviceForm(page, true);
  assert(await body.evaluate(el => el.scrollTop > 0), "测试回顶前，正文应已滚离顶部");
  await page.locator("#btn-device-top").click();
  await page.waitForFunction(() => document.querySelector("#device-modal .modal-body").scrollTop === 0);
  await check("点击回到顶部", "top");

  // 模拟缩小浏览器高度后，用 Tab 遍历底部开关和去重输入，再用滚轮返回首行。
  try {
    await page.setViewportSize({ width: viewport.width, height: 480 });
    await wheelDeviceForm(page, true);
    await page.locator("#dev-noread-tokens").focus();
    await page.keyboard.press("Tab");
    await check("键盘聚焦忽略开关");
    await page.keyboard.press("Tab");
    await page.keyboard.press("Tab");
    await minutes.focus();
    await check("缩高后聚焦自定义分钟数", "focus");
    await wheelDeviceForm(page, false);
    await check("缩高后回到顶部", "top");
    await inspect(`scroll-${mode}-compact`);
  } finally {
    await page.setViewportSize(viewport);
  }
  await wheelDeviceForm(page, true);
}

async function exercise(page, baseURL, work, scrollFailures) {
  const errors = [];
  const databaseActions = [];
  const deviceWrites = [];
  let lastDevicePayload;
  const { width, height } = page.viewportSize();
  page.setDefaultTimeout(10000);
  page.on("pageerror", error => errors.push(error.message));
  page.on("response", response => {
    if (response.status() >= 400) errors.push(`${response.status()} ${response.url()}`);
  });
  await page.route("**/*", route => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.pathname.startsWith("/api/devices") && ["POST", "PUT"].includes(request.method())) {
      deviceWrites.push(request.method());
      lastDevicePayload = request.postDataJSON();
    }
    if (url.pathname.startsWith("/api/database/") && request.method() !== "GET") {
      databaseActions.push(url.pathname);
      const body = request.postDataJSON();
      if (body?.sqlServerEnabled || body?.sqlServerHost || body?.sqlServerCustomConnectionString) {
        errors.push("阻止向非空 SQL 目标提交测试配置");
        return route.abort();
      }
    }
    if (url.origin === baseURL) return route.continue();
    errors.push(`页面请求了外部资源 ${url.origin}`);
    return route.abort();
  });

  const id = name => page.locator("#" + name);
  const nav = view => page.locator(`[data-nav="${view}"]`).click();
  async function backdropPoint(modalId, targetY) {
    const dialog = await id(modalId).locator(".modal").boundingBox();
    const x = dialog.x / 2;
    const y = targetY ?? dialog.y + dialog.height / 2;
    const hit = await page.evaluate(({ x, y }) => document.elementFromPoint(x, y)?.id, { x, y });
    assert.equal(hit, modalId, "测试位置应落在弹窗外的空白遮罩上");
    return { x, y };
  }
  async function action(method, endpoint, trigger) {
    const [response] = await Promise.all([
      page.waitForResponse(res => res.request().method() === method &&
        new URL(res.url()).pathname === "/api/" + endpoint),
      trigger()
    ]);
    assert(response.ok(), `${method} ${endpoint} 返回 ${response.status()}`);
    return response.json();
  }
  async function inspect(stage) {
    if (stage === "init" || stage === "logout") await page.locator('#sky-canvas[data-scene="login"]').waitFor();
    const { visible, content } = await page.evaluate(async () => {
      await document.fonts.ready;
      const root = document.documentElement;
      return { visible: root.clientWidth, content: root.scrollWidth };
    });
    assert(content <= visible, `${width}×${height} ${stage} 页面宽 ${content}px，超过可视宽 ${visible}px`);
    assert.deepEqual(errors, []);
    if (screenshotDirectory) {
      const file = path.join(screenshotDirectory, `${width}x${height}-${stage}.png`);
      await page.screenshot({ path: file, animations: "disabled" });
    }
  }
  async function inspectLogTable(tab) {
    const table = page.locator(`#log-tab-${tab} .table-wrap`);
    const overflow = await table.evaluate(async wrapper => {
      await document.fonts.ready;
      return [wrapper, ...wrapper.querySelectorAll("*")]
        .filter(el => el.clientWidth > 0 && el.scrollWidth > el.clientWidth &&
          (el === wrapper || /auto|scroll/.test(getComputedStyle(el).overflowX)))
        .map(el => `${el.id || el.className || el.tagName} ${el.scrollWidth}px > ${el.clientWidth}px`);
    });
    assert.deepEqual(overflow, [], `${width}×${height} ${tab} 存在横向滚动 ${overflow.join(", ")}`);
  }
  async function checkTheme(theme) {
    await page.locator(`html[data-theme="${theme}"]`).waitFor();
    const scene = page.locator(".sky-scene");
    if (theme === "stars") {
      await scene.locator('#sky-canvas[data-scene="dashboard"]').waitFor();
      await page.waitForFunction(() => document.querySelector(".sky-scene #sky-canvas")?.width >= 320);
    } else {
      await scene.waitFor({ state: "hidden" });
    }
  }
  async function checkSurface(selector, glass = true) {
    const result = await page.locator(selector).evaluate(panel => {
      const style = getComputedStyle(panel);
      const surface = document.createElement("span").style;
      surface.color = style.getPropertyValue("--surface");
      const textBlurred = [panel, ...panel.querySelectorAll("*")].some(el =>
        (el.textContent.trim() || el.matches("input, textarea")) && getComputedStyle(el).filter.includes("blur("));
      return {
        supported: CSS.supports("backdrop-filter", "blur(1px)") &&
          !matchMedia("(prefers-reduced-transparency: reduce), (forced-colors: active)").matches,
        blur: parseFloat(style.backdropFilter?.match(/blur\(([^)]+)\)/)?.[1]) > 0,
        alpha: Number(style.backgroundColor.match(/(?:^rgba\(.*,|\/)\s*([\d.]+)\)$/)?.[1] ?? 1),
        original: style.backgroundColor === surface.color,
        textBlurred
      };
    });
    assert(!result.textBlurred, `${selector} 文字被 filter 模糊`);
    if (glass && result.supported) {
      assert(result.blur && result.alpha < 1, `${selector} 缺少背景模糊或透光效果`);
    } else if (!glass) {
      assert(!result.blur && result.alpha === 1 && result.original, `${selector} 浅色模式应使用不透明的原始面板色`);
    }
  }

  const key = randomUUID();
  for (const file of ["index.html", "app.js", "styles.css"]) {
    const expected = fs.readFileSync(path.join(__dirname, "../src/ReaderCollector.Host/wwwroot", file));
    const response = await page.request.get(file === "index.html" ? "/" : "/" + file, { maxRedirects: 0 });
    assert(response.ok() && (await response.body()).equals(expected), file + " 与源码不一致");
  }
  await page.goto("/");
  await id("auth-init-form").waitFor();
  await checkSurface(".auth-card");
  await inspect("init");
  await id("init-key-input").fill(key);
  await id("init-key-confirm").fill(key);
  await action("POST", "auth/init", () => id("init-submit-btn").click());
  await page.locator("#devices-tbody [data-placeholder=empty]").waitFor();
  if (screenshotDirectory) await page.locator("#toast-container .toast").first().waitFor({ state: "hidden" });
  await inspect("empty");
  await checkTheme("stars");
  await checkSurface(".device-panel");
  await id("btn-theme").click();
  await checkTheme("light");
  await inspect("empty-light");
  await page.reload({ waitUntil: "domcontentloaded" });
  await page.locator("#devices-tbody [data-placeholder=empty]").waitFor();
  await checkTheme("light");
  await checkSurface(".device-panel", false);
  await id("btn-theme").click();
  await checkTheme("stars");
  await id("btn-import-devices").click();
  await id("import-modal").waitFor();
  await page.keyboard.press("Escape");
  await id("import-modal").waitFor({ state: "hidden" });
  await id("btn-import-devices").click();
  await id("import-modal").waitFor();
  const backdrop = await backdropPoint("import-modal");
  await page.mouse.click(backdrop.x, backdrop.y);
  await id("import-modal").waitFor({ state: "hidden" });

  const deviceId = "LOCAL_CCD_01";
  const row = page.locator(`#devices-tbody tr[data-id="${deviceId}"]`);
  const ignoreNoRead = id("dev-ignore-noread");
  const noReadTokens = id("dev-noread-tokens");
  const ignoreLabel = page.locator('label[for="dev-ignore-noread"]');
  const traceType = id("dev-trace-type");
  const zone = id("dev-zone");
  await id("btn-add-device").click();
  await id("device-modal").waitFor();
  await page.locator("#dev-id:focus").waitFor();
  await checkSurface("#device-modal .modal");
  assert.equal(await ignoreNoRead.isChecked(), true, "新增设备应默认忽略 NoRead");
  assert.equal(await noReadTokens.inputValue(), "NoRead,NR");
  assert.equal(await traceType.evaluate(el => el.tagName), "SELECT");
  assert.deepEqual(await traceType.evaluate(el => [...el.options].map(o => o.value).sort()), ["TrackIn", "TrackOut"]);
  assert.equal(await traceType.inputValue(), "TrackIn");
  await inspect("device-top");
  await id("dev-id").fill(deviceId);
  const name = id("dev-name");
  await name.fill("本机测试读码器");
  await name.press("End");
  await name.scrollIntoViewIfNeeded();
  const box = await name.boundingBox();
  const outside = await backdropPoint("device-modal", box.y + box.height / 2);
  await page.mouse.move(box.x + box.width / 2, outside.y);
  await page.mouse.down();
  await page.mouse.move(outside.x, outside.y, { steps: 12 });
  await page.mouse.up();
  assert(await id("device-modal").isVisible(), "从输入框拖到遮罩松开鼠标误关了弹窗");
  assert.equal(await name.inputValue(), "本机测试读码器");
  assert(await name.evaluate(el => el.selectionEnd > el.selectionStart), "拖选后应保留已选中的文字");
  assert.equal(await id("dev-id").inputValue(), deviceId);
  assert.deepEqual(deviceWrites, [], "拖选文字意外提交了设备");
  await zone.fill("测试区");
  await zone.press("Tab");
  await id("dev-enabled-label").click();
  assert.equal(await id("dev-enabled").isChecked(), false);
  await id("dev-host").fill("127.0.0.1");
  await checkDeviceScroll(page, "add", inspect, scrollFailures);
  await inspect("device-modal");
  await traceType.scrollIntoViewIfNeeded();
  await traceType.selectOption("TrackOut");
  assert.equal(await traceType.inputValue(), "TrackOut");
  await inspect("trace-type");
  const deviceMinutes = id("dev-dedup-minutes");
  await checkMinutes(deviceMinutes, 30);
  for (const invalid of ["", "0", "0.001", "-1", "1440.1"]) {
    await deviceMinutes.fill(invalid);
    await id("device-submit-btn").click();
    await id("device-form-alert").waitFor();
    assert.deepEqual(deviceWrites, [], "设备去重时间超出范围时仍然提交");
  }
  await deviceMinutes.fill("0.5");
  const created = await action("POST", "devices", () => id("device-submit-btn").click());
  assert.equal(created.deviceId, deviceId);
  assert.equal(created.isEnabled, false);
  assert.equal(created.host, "127.0.0.1");
  assert.equal(created.ignoreNoRead, true);
  assert.equal(created.dedupWindowSeconds, 30);
  assert.equal(created.traceType, "TrackOut");
  assert.equal(created.networkZone, "测试区");
  await row.waitFor();
  assert.match(await row.locator(".meta-chip-dedup").innerText(), /0\.50*\s*(?:分|min)/i);
  assert.match(await row.locator(".device-count").textContent(), /忽略/);
  assert.equal((await row.locator(".device-rate").textContent()).trim(), "—");
  assert.match(await id("kpi-barcodes-sub").textContent(), /忽略/);
  await id("filter-device-zone").selectOption("测试区");
  await id("filter-device-state").selectOption("Disabled");
  await id("filter-device-search").fill("local_ccd");
  await row.waitFor();
  await inspect("devices");
  await id("filter-device-search").fill("不存在的设备");
  await page.locator('#devices-tbody [data-action="reset"]').click();
  await row.waitFor();
  for (const filter of ["search", "zone", "state"]) {
    assert.equal(await id("filter-device-" + filter).inputValue(), "");
  }

  // 再开新增表单验证区域选择，不提交第二台设备。
  await id("btn-add-device").click();
  await page.locator("#dev-id:focus").waitFor();
  assert(await zone.isEditable());
  const zoneOptions = id("dev-zone-options");
  const existingZone = zoneOptions.locator('[role="option"]').filter({ hasText: "测试区" });
  await id("dev-zone-toggle").click();
  await existingZone.waitFor();
  if (screenshotDirectory) await page.locator("#toast-container .toast").first().waitFor({ state: "hidden" });
  await inspect("zone-options");
  await page.keyboard.press("Escape");
  await zoneOptions.waitFor({ state: "hidden" });
  assert(await id("device-modal").isVisible(), "区域列表打开时 Esc 应仅收起列表");
  await id("dev-zone-toggle").click();
  await existingZone.click();
  assert.equal(await zone.inputValue(), "测试区");
  await zoneOptions.waitFor({ state: "hidden" });
  await zone.fill("手输新区");
  await existingZone.waitFor({ state: "hidden" });
  await zone.press("Enter");
  assert.equal(await id("device-form-alert").isVisible(), false, "手动输入区域后按 Enter 不应触发表单提交");
  await zone.press("Tab");
  assert.equal(await zone.inputValue(), "手输新区", "自定义区域失焦后丢失");
  await zone.fill("测试");
  await existingZone.waitFor();
  await zone.press("ArrowDown");
  await zone.press("Enter");
  await zoneOptions.waitFor({ state: "hidden" });
  assert.equal(await zone.inputValue(), "测试区");
  await page.keyboard.press("Escape");
  await id("device-modal").waitFor({ state: "hidden" });
  assert.deepEqual(deviceWrites, ["POST"], "区域选择意外提交了设备");

  for (const next of [false, true]) {
    await row.locator('[data-action="edit"]').click();
    await id("device-modal").waitFor();
    await page.locator("#dev-name:focus").waitFor();
    assert.equal(await ignoreNoRead.isChecked(), !next, "重开编辑弹窗后 NoRead 开关状态不正确");
    assert.equal(await noReadTokens.inputValue(), "NoRead,NR");
    assert.equal(await traceType.inputValue(), next ? "TrackIn" : "TrackOut", "重开后追踪类型不一致");
    assert.equal(await id("dev-dedup-mode").inputValue(), "custom");
    await checkMinutes(deviceMinutes, next ? 75 : 30);
    if (!next) await checkDeviceScroll(page, "edit", inspect, scrollFailures);
    else await wheelDeviceForm(page, true);
    await ignoreLabel.scrollIntoViewIfNeeded();
    if (!next) await inspect("noread");
    await ignoreLabel.click();
    assert.equal(await ignoreNoRead.isChecked(), next);
    if (next) {
      for (const invalid of ["", ","]) {
        await noReadTokens.fill(invalid);
        await id("device-submit-btn").click();
        await id("device-form-alert").waitFor();
        assert.match(await id("device-form-alert").innerText(), /关键字/);
        assert.equal(await id("device-modal").isVisible(), true);
        assert.deepEqual(deviceWrites, ["POST", "PUT"], "无效的 NoRead 关键字触发了保存");
      }
      await noReadTokens.fill("NoRead,NR");
      await id("dev-dedup-mode").selectOption("off");
    } else {
      await deviceMinutes.fill("1.25");
      await traceType.selectOption("TrackIn");
    }
    const updated = await action("PUT", `devices/${deviceId}`, () => id("device-submit-btn").click());
    assert.equal(updated.ignoreNoRead, next);
    assert.equal(updated.isEnabled, false);
    assert.equal(updated.dedupWindowSeconds, next ? 0 : 75);
    assert.equal(updated.traceType, "TrackIn");
    await id("device-modal").waitFor({ state: "hidden" });
  }
  assert.deepEqual(deviceWrites, ["POST", "PUT", "PUT"]);
  // 旧设备的正毫秒值优先于 0 和 -1。未改模式时保留原值，明确选择跟随后才清除。
  for (const seconds of [0, -1]) {
    const seeded = await page.request.put(`/api/devices/${deviceId}`, {
      data: { ...lastDevicePayload, isEnabled: false, host: "127.0.0.1", dedupWindowSeconds: seconds, dedupWindowMs: 250 }
    });
    assert(seeded.ok(), "本机旧设备样本写入失败");
    await action("GET", "devices", () => id("btn-refresh-devices").click());
    await row.locator(".meta-chip-dedup").filter({ hasText: "0.0041667" }).waitFor();
    await row.locator('[data-action="edit"]').click();
    await page.locator("#dev-name:focus").waitFor();
    assert.equal(await id("dev-dedup-mode").inputValue(), "legacy");
    assert.match(await id("dev-dedup-hint").innerText(), /0\.0041667 分钟/);
    const kept = await action("PUT", `devices/${deviceId}`, () => id("device-submit-btn").click());
    assert.equal(kept.dedupWindowSeconds, seconds);
    assert.equal(kept.dedupWindowMs, 250);
    await id("device-modal").waitFor({ state: "hidden" });
    await row.locator('[data-action="edit"]').click();
    await page.locator("#dev-name:focus").waitFor();
    await id("dev-dedup-mode").selectOption("global");
    const cleared = await action("PUT", `devices/${deviceId}`, () => id("device-submit-btn").click());
    assert.equal(cleared.dedupWindowSeconds, -1);
    assert.equal(cleared.dedupWindowMs, 0);
    await id("device-modal").waitFor({ state: "hidden" });
    await row.locator(".meta-chip-dedup").waitFor({ state: "hidden" });
  }
  await row.locator('[data-action="logs"]').click();
  await page.locator("#live-sse-status.sse-connected").waitFor();
  await checkSurface("#log-tab-live");
  assert.equal(await id("live-device-filter").inputValue(), deviceId);
  await id("btn-live-pause").click();
  await page.locator("#live-sse-status.sse-paused").waitFor();
  await id("btn-live-pause").click();
  await nav("devices");
  await page.locator("#live-sse-status.sse-connected").waitFor({ state: "attached" });

  const config = await action("GET", "database/config", () => nav("database"));
  await checkSurface(".db-panel");
  assert.equal(config.sqlServerEnabled, false);
  assert.equal(config.sqlServerHost, "");
  assert.equal(config.sqlServerUsingCustomConnectionString, false);
  assert.equal(path.resolve(config.sqliteDatabasePath), path.join(work, "data", "collector.db"));
  await page.locator("#db-fields:enabled").waitFor();
  assert.equal(await id("db-sql-enabled").isChecked(), false);
  assert.equal(await id("db-sql-host").inputValue(), "");
  assert.equal(await id("db-sql-custom-conn").inputValue(), "");
  const probe = await action("POST", "database/test", () => id("btn-db-test").click());
  assert.equal(probe.enabled, false);
  assert.equal(probe.healthy, false);
  await page.locator("#db-test-result .tag-error").waitFor();
  assert.match(await id("db-test-result").innerText(), /连接异常/);

  const batchSize = id("db-sql-batch-size");
  const globalMinutes = id("db-global-dedup-min");
  const sqlMinutes = id("db-sql-dedup-min");
  async function checkWindows(globalSeconds, sqlSeconds) {
    await checkMinutes(globalMinutes, globalSeconds);
    await checkMinutes(sqlMinutes, sqlSeconds);
  }
  async function saveAndReloadWindows(globalSeconds, sqlSeconds) {
    const saved = await action("PUT", "database/config", () => id("btn-db-save").click());
    await id("db-edit-status").waitFor({ state: "hidden" });
    const loaded = await action("GET", "database/config", () => id("btn-db-reload").click());
    for (const snapshot of [saved, loaded]) {
      assert.equal(snapshot.sqlServerEnabled, false);
      assert.equal(snapshot.globalIngestDedupWindowSeconds, globalSeconds);
      assert.equal(snapshot.sqlServerDedupWindowSeconds, sqlSeconds);
    }
    await page.locator("#db-fields:enabled").waitFor();
    await checkWindows(globalSeconds, sqlSeconds);
  }

  assert.equal(config.globalIngestDedupWindowSeconds, 47);
  assert.equal(config.sqlServerDedupWindowSeconds, 17);
  await checkWindows(47, 17);
  await batchSize.fill("1.5");
  await id("db-test-result").waitFor({ state: "hidden" });
  await id("btn-db-save").click();
  await id("db-config-alert").waitFor();
  assert.match(await id("db-config-alert").innerText(), /整数/);
  assert.equal(await batchSize.inputValue(), "1.5", "单批条数被静默取整");
  await batchSize.fill(String(config.sqlServerBatchSize));
  for (const field of [globalMinutes, sqlMinutes]) {
    const original = await field.inputValue();
    for (const invalid of ["", "0.001", "-0.5", "1440.1"]) {
      await field.fill(invalid);
      await id("db-config-alert").waitFor({ state: "hidden" });
      await id("btn-db-save").click();
      await id("db-config-alert").waitFor();
      assert.equal(await field.inputValue(), invalid, "超范围的分钟数被静默改写");
    }
    await field.fill(original);
  }
  assert.deepEqual(databaseActions, ["/api/database/test"], "非法数值触发了数据库请求");
  await globalMinutes.fill("1.5");
  await sqlMinutes.fill("0.5");
  await id("db-config-alert").waitFor({ state: "hidden" });
  await id("db-edit-status").waitFor();
  await nav("devices");
  await nav("database");
  await id("db-edit-status").waitFor();
  await checkWindows(90, 30);
  await inspect("database");
  await id("btn-db-reload").click();
  await page.locator('#confirm-modal .modal-footer [data-close-modal="confirm-modal"]').click();
  await checkWindows(90, 30);
  await id("btn-db-reload").click();
  await action("GET", "database/config", () => id("confirm-modal-ok").click());
  await id("db-edit-status").waitFor({ state: "hidden" });
  await checkWindows(47, 17);
  assert.equal(await id("db-sql-enabled").isChecked(), false);
  // 仅改批大小时，四位小数回写应恢复原始秒数。
  await batchSize.fill(String(config.sqlServerBatchSize + 1));
  await saveAndReloadWindows(47, 17);
  assert.deepEqual(databaseActions, ["/api/database/test", "/api/database/config"]);
  await globalMinutes.fill("0.5");
  await sqlMinutes.fill("1.25");
  await saveAndReloadWindows(30, 75);
  await globalMinutes.fill("0.0167");
  await sqlMinutes.fill("0.025");
  await saveAndReloadWindows(1, 2);
  await globalMinutes.fill("0.5");
  await sqlMinutes.fill("0");
  await batchSize.fill(String(config.sqlServerBatchSize));
  await saveAndReloadWindows(30, 0);
  const rules = page.locator(".dedup-help");
  if (screenshotDirectory) await page.locator("#toast-container .toast").first().waitFor({ state: "hidden" });
  await rules.locator("summary").click();
  assert.match(await rules.innerText(), /不会逐条查询 SQLite/);
  await page.waitForFunction(() => document.querySelector(".dedup-help").getBoundingClientRect().bottom <=
    document.querySelector(".db-form-footer").getBoundingClientRect().top);
  await inspect("dedup-help");
  await rules.locator("summary").click();
  await globalMinutes.fill("1440");
  await sqlMinutes.fill("1440");
  await saveAndReloadWindows(86400, 86400);
  await globalMinutes.fill("0");
  await sqlMinutes.fill("0");
  await saveAndReloadWindows(0, 0);
  await nav("logs");
  await page.locator("#live-sse-status.sse-connected").waitFor();
  assert.equal(await id("live-device-filter").inputValue(), deviceId);
  assert.equal(await page.locator("#live-log-body .term-dev").filter({ hasText: "SYSTEM" }).count(), 0,
    "指定设备日志中混入了数据库保存审计");
  await inspect("live");
  await action("GET", "logs/barcodes", () => id("log-tab-history-button").click());
  const events = await action("GET", "logs/events", () => page.locator('[data-history-mode="events"]').click());
  assert(events.totalCount > 0, "系统审计事件未写入");
  await id("history-tbody").getByText(events.items[0].message).first().waitFor();
  await inspectLogTable("history");
  await inspect("history");
  await action("GET", "logs/files", () => id("log-tab-files-button").click());
  await page.locator("#files-tbody [data-download-date]").first().waitFor();
  await inspectLogTable("files");
  await inspect("files");
  await id("log-tab-files-button").press("Home");
  await id("log-tab-live").waitFor();
  await action("POST", "auth/logout", () => id("btn-logout").click());
  await id("auth-login-form").waitFor();
  await page.waitForFunction(async () => {
    const response = await fetch("/api/health", { cache: "no-store" });
    return response.ok && (await response.json()).activeSseClients === 0;
  }, null, { polling: 100, timeout: 5000 });
  assert.equal((await page.request.get("/api/database/config")).status(), 401);
  await inspect("logout");
  const status = scrollFailures.length ? "FAIL" : "PASS";
  console.log(`${status} ${width}×${height} 初始化、主题切换、追踪类型、区域输入与选择、拖选与遮罩点击、NoRead、弹窗滚动、筛选、草稿测试、分钟去重、整数校验与保存、日志、登出、页面及表格宽度和脚本异常检查`);
}

async function exerciseDeviceCards(browser, baseURL) {
  const page = await browser.newPage({ baseURL, viewport: { width: 1440, height: 900 }, locale: "zh-CN" });
  page.setDefaultTimeout(8000);
  const errors = [];
  const listeners = [];
  const sockets = new Set();
  const byId = id => page.locator("#" + id);
  const card = page.locator('#devices-cards [data-id="RDR_01"]');
  const time = name => byId("detail-" + name + "-at").getAttribute("datetime");
  const inspect = async name => {
    const overflow = await page.evaluate(() => {
      const items = [document.documentElement, ...document.querySelectorAll(".device-card, .card-actions, #device-detail-modal .modal-body")];
      return items.filter(el => el.clientWidth && el.scrollWidth > el.clientWidth + 1).map(el => el.className || el.tagName);
    });
    assert.deepEqual(overflow, [], name + " 存在横向溢出");
    const wrapped = await page.locator(".card-stats .rate-bar-wrap span").evaluateAll(spans =>
      spans.some(s => s.offsetHeight > Math.ceil(parseFloat(getComputedStyle(s).lineHeight))));
    assert(!wrapped, name + " 读码率意外换行");
    assert.deepEqual(errors, []);
    if (screenshotDirectory) await page.screenshot({ path: path.join(screenshotDirectory, name + ".png"), animations: "disabled" });
  };
  page.on("pageerror", error => errors.push(error.message));
  try {
    await page.goto("/");
    const key = randomUUID();
    await byId("init-key-input").fill(key);
    await byId("init-key-confirm").fill(key);
    await byId("init-submit-btn").click();
    await page.locator('#devices-tbody [data-placeholder="empty"]').waitFor();
    assert.equal(await byId("view-list").getAttribute("aria-pressed"), "true");
    await byId("view-cards").click();
    await page.locator('#devices-cards [data-placeholder="empty"]').waitFor();
    const names = ["上料工位", "定位工位", "下料工位", "复检工位", "贴合工位", "终检工位"];
    const devices = [];
    for (const [i, name] of names.entries()) {
      const listener = net.createServer(socket => {
        socket.on("error", () => socket.destroy());
        sockets.add(socket);
        socket.on("close", () => sockets.delete(socket));
        socket.write("PNL-2408-0" + (i + 1) + "\r\n");
      });
      listeners.push(listener);
      listener.listen(0, "127.0.0.1");
      await once(listener, "listening");
      devices.push({
        deviceId: "RDR_0" + (i + 1), deviceName: name + "读码器", networkZone: i < 3 ? "一号线" : "二号线",
        mainEqpId: i < 3 ? "AOI-01" : "AOI-02", host: "127.0.0.1", port: listener.address().port,
        traceType: i % 2 ? "TrackOut" : "TrackIn", ignoreNoRead: i % 2 === 0, noReadTokens: "NoRead,NR",
        dedupWindowSeconds: i % 2 ? 60 : -1, isEnabled: i !== 4, maxReconnectDelayMs: 1000
      });
    }
    const response = await page.request.post("/api/devices/import", { data: { devices } });
    assert.equal((await response.json()).imported, devices.length);
    // Finish seeding before reloading, so the first messages cannot fall between two SSE streams.
    const deadline = Date.now() + 8000;
    while (true) {
      const list = await (await page.request.get("/api/devices")).json();
      if (list.length === devices.length && list.every(d => !d.isEnabled || d.lastBarcode)) break;
      assert(Date.now() < deadline, "未收到模拟条码 " + JSON.stringify(list.map(d => [d.deviceId, d.state, d.lastBarcode])));
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    await page.reload();
    await card.locator(".barcode-chip").waitFor();
    assert.equal(await byId("view-cards").getAttribute("aria-pressed"), "true");
    assert.equal(await page.locator(".device-card").count(), devices.length);
    await byId("filter-device-zone").selectOption("一号线");
    assert.equal(await page.locator(".device-card").count(), 3);
    await byId("filter-device-search").fill("RDR_01");
    await byId("view-list").click();
    assert.equal(await page.locator("#devices-tbody tr[data-id]").count(), 1);
    await page.locator('#devices-tbody [data-action="detail"]').press("Enter");
    await byId("device-detail-modal").waitFor();
    const first = await time("first-connected");
    assert(first && first === await time("last-connected"));
    assert.equal(await time("last-disconnected"), null);
    await page.keyboard.press("Escape");
    await byId("view-cards").click();
    await byId("filter-device-search").fill("");
    await byId("filter-device-zone").selectOption("");
    await byId("filter-device-state").selectOption("Disabled");
    await page.locator('.device-card [data-action="detail"]').click();
    assert.equal(await time("first-connected"), null);
    await page.keyboard.press("Escape");
    await byId("filter-device-state").selectOption("");
    await page.evaluate(() => window.scrollTo(0, 0));
    await page.mouse.move(0, 0);
    await inspect("cards");
    await byId("btn-theme").click();
    await inspect("cards-light");
    await byId("btn-theme").click();
    await card.locator('[data-action="detail"]').click();
    // Keep the detail open across an actual socket loss and recovery, without periodic polling.
    await page.route("**/api/devices", route => route.abort());
    const stopped = once(listeners[0], "close");
    listeners[0].close();
    for (const socket of sockets) if (socket.localPort === devices[0].port) socket.destroy();
    await stopped;
    await page.locator("#detail-state.state-Reconnecting").waitFor();
    const loss = await time("last-disconnected");
    assert(loss && Date.parse(loss) >= Date.parse(first));
    assert.equal(await time("first-connected"), first);
    await inspect("detail-retrying");
    listeners[0].listen(devices[0].port, "127.0.0.1");
    await once(listeners[0], "listening");
    await page.locator("#detail-state.state-Connected").waitFor();
    assert.equal(await time("first-connected"), first);
    assert.equal(await time("last-disconnected"), loss);
    assert(Date.parse(await time("last-connected")) > Date.parse(loss));
    await page.unroute("**/api/devices");
    await inspect("detail-recovered");
    await page.setViewportSize({ width: 390, height: 844 });
    await inspect("detail-mobile");
    await byId("detail-edit").click();
    await byId("device-modal").waitFor();
    await page.keyboard.press("Escape");
    await card.evaluate(el => window.scrollBy(0, el.getBoundingClientRect().top - 122));
    await inspect("cards-mobile");
    await page.setViewportSize({ width: 320, height: 640 });
    await card.evaluate(el => window.scrollBy(0, el.getBoundingClientRect().top - 122));
    await inspect("cards-narrow");
    await card.locator('[data-action="detail"]').click();
    await inspect("detail-narrow");
    await byId("detail-logs").click();
    await byId("logs-view").waitFor();
    assert.equal(await byId("live-device-filter").inputValue(), "RDR_01");
    assert.deepEqual(errors, []);
    console.log("PASS 列表和卡片切换、记忆与筛选，首次连接、断联和恢复的 SSE 实时更新，详情跳转和窄屏布局");
  } catch (error) {
    console.error("设备视图异常", errors, (await byId("devices-view").innerText()).slice(0, 420));
    throw error;
  } finally {
    await page.close();
    for (const listener of listeners) if (listener.listening) listener.close();
    for (const socket of sockets) socket.destroy();
  }
}

async function main() {
  const browser = await chromium.launch({ channel: "chrome", headless: true });
  const failures = [];
  try {
    if (process.env.RC_CARDS_ONLY !== "1") {
      const exerciseMobileLogin = require("./MobileLogin.cjs");
      await withHost(baseURL => exerciseMobileLogin(browser, baseURL));
      if (process.env.RC_LOGIN_ONLY === "1") return;
    }
    await withHost(baseURL => exerciseDeviceCards(browser, baseURL));
    if (process.env.RC_CARDS_ONLY === "1") return;
    for (const viewport of [{ width: 1280, height: 720 }, { width: 390, height: 844 }, { width: 1912, height: 948 }]) {
      await withHost(async (baseURL, work) => {
        const page = await browser.newPage({ baseURL, viewport, locale: "zh-CN" });
        try {
          const scrollFailures = [];
          await exercise(page, baseURL, work, scrollFailures);
          failures.push(...scrollFailures);
        } catch (error) {
          console.error(`FAIL ${viewport.width}×${viewport.height}`, error);
          failures.push(error.message);
        } finally {
          await page.close();
        }
      });
    }
    assert.equal(failures.length, 0, "浏览器回归检查失败，详见上方各阶段测量结果");
  } finally {
    await browser.close();
  }
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
