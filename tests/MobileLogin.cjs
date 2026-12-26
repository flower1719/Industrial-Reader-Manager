"use strict";

const assert = require("node:assert/strict");
const { randomUUID } = require("node:crypto");
const { devices } = require("playwright");

// Smoke-Web.cjs 的 withHost 为本用例单独创建空库和本机临时端口。
module.exports = async function exerciseMobileLogin(browser, baseURL) {
  assert.match(baseURL, /^http:\/\/127\.0\.0\.1:\d+$/);
  const page = await browser.newPage({
    ...devices["Pixel 7"], baseURL, locale: "zh-CN", serviceWorkers: "block"
  });
  const key = randomUUID();
  const input = page.locator("#login-key-input");
  const submit = page.locator("#login-submit-btn");
  const alert = page.locator("#auth-alert");
  const shell = page.locator("#app-shell");
  const login = baseURL + "/api/auth/login";
  const status = baseURL + "/api/auth/status";
  const errors = [];
  const held = [];
  let mode = "normal", posts = 0, checks = 0, deviceReads = 0, expectedPosts = 0;
  let checksBefore, readsBefore;

  async function ready() {
    await page.locator("#login-submit-btn:enabled").waitFor();
    assert.equal(await submit.innerText(), "验证进入");
    assert(await input.isEnabled());
    assert(await shell.isHidden());
  }

  async function enter(scenario, value = key, keyboard = false) {
    mode = scenario;
    checksBefore = checks;
    readsBefore = deviceReads;
    expectedPosts++;
    await input.fill(value);
    await Promise.all([
      page.waitForRequest(login),
      keyboard ? input.press("Enter") : submit.tap()
    ]);
  }

  async function rejected(message) {
    await alert.filter({ hasText: message }).waitFor();
    await ready();
    assert.equal(posts, expectedPosts, mode + " 不得重复发送密钥");
    assert.equal(deviceReads, readsBefore, mode + " 未确认会话就读取了设备");
    for (const route of held.splice(0)) await route.abort();
  }

  async function verifyAndLogout() {
    await page.locator("#devices-tbody [data-placeholder=empty]").waitFor();
    assert(await shell.isVisible());
    assert((await page.context().cookies(baseURL)).some(c => c.name === "rc_session" && c.httpOnly));
    assert.equal(await input.inputValue(), "");
    assert.equal(posts, expectedPosts, mode + " 不得自动重发密钥");
    assert.equal(checks, checksBefore + 1, mode + " 应查询一次实际会话");
    await page.locator("#btn-logout").tap();
    await ready();
    assert(!(await page.context().cookies(baseURL)).some(c => c.name === "rc_session"));
  }

  try {
    page.setDefaultTimeout(6000);
    page.on("pageerror", error => errors.push(error.message));
    page.on("request", req => {
      if (req.url() === login && req.method() === "POST") posts++;
      if (req.url() === status) checks++;
      if (new URL(req.url()).pathname === "/api/devices") deviceReads++;
    });
    await page.route("**/*", async route => {
      const url = route.request().url();
      if (new URL(url).origin !== baseURL) {
        errors.push("阻止外部请求 " + new URL(url).origin);
        return route.abort();
      }
      if (url !== login && url !== status) return route.continue();
      if (mode === "offline") return route.abort("internetdisconnected");
      if (mode === "stallBoth" || (mode === "suspended" && url === login)) {
        held.push(route); // 不发送响应头，等页面超时后再释放路由。
        return;
      }
      if (url === login && mode === "locked") {
        return route.fulfill({
          status: 429, headers: { "Retry-After": "3" },
          json: { error: "已临时锁定", retryAfterSeconds: 3 }
        });
      }
      if (url === login && mode === "noCookie") {
        // 使用真实校验结果，但清除 route.fetch 共享的 Cookie 且不转发 Set-Cookie。
        const response = await route.fetch({ maxRedirects: 0 });
        await page.context().clearCookies();
        return route.fulfill({ status: response.status(), json: await response.json() });
      }
      return route.continue();
    });

    await page.clock.install();
    await page.goto("/");
    assert(await page.evaluate(() => navigator.maxTouchPoints > 0 && /Android/.test(navigator.userAgent)));
    await page.locator("#init-key-input").fill(key);
    await page.locator("#init-key-confirm").fill(key);
    checksBefore = checks;
    await page.locator("#init-submit-btn").tap();
    await verifyAndLogout();

    // 仅一次真正的错误密钥，其余故障通过拦截模拟。
    const [wrong] = await Promise.all([
      page.waitForResponse(login), enter("invalid", randomUUID())
    ]);
    assert.equal(wrong.status(), 401);
    await rejected(/密钥.*(错误|不正确)/);
    await enter("keyboard", key, true);
    await verifyAndLogout();

    await enter("locked");
    await alert.filter({ hasText: /锁定/ }).waitFor();
    assert(await input.isDisabled() && await submit.isDisabled());
    await page.locator("#auth-login-form").dispatchEvent("submit");
    await page.clock.fastForward(3500);
    await ready();
    assert.equal(posts, expectedPosts, "锁定期间仍提交了密钥");

    await enter("offline");
    await rejected(/网络|无法连接|离线/);
    await enter("noCookie");
    await rejected(/Cookie/i);
    assert.equal(checks, checksBefore + 1);

    // 登录和补查会话都卡在响应头。第二次表单提交也不能触发新的 POST。
    await enter("stallBoth");
    await page.locator("#auth-login-form").dispatchEvent("submit");
    await page.clock.fastForward(8000);
    assert(await submit.isDisabled());
    assert.equal(checks, checksBefore);
    await Promise.all([page.waitForRequest(status), page.clock.fastForward(2200)]);
    assert(await submit.isDisabled());
    await page.clock.fastForward(3100);
    await rejected(/超时/);
    assert.equal(checks, checksBefore + 1);

    // 只移动系统时间，不运行定时器，模拟 Android 从后台恢复。
    await enter("suspended");
    await page.clock.setSystemTime(await page.evaluate(() => Date.now() + 15000));
    await page.evaluate(() => {
      window.dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true }));
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await rejected(/超时/);
    assert.equal(checks, checksBefore + 1);

    // 真实 POST 已设置 HttpOnly Cookie，模拟收到了响应头却始终读不完正文。
    await page.evaluate(() => {
      const original = window.fetch;
      window.fetch = async function holdLoginBody(...args) {
        const response = await original(...args);
        if (new URL(response.url).pathname !== "/api/auth/login") return response;
        window.fetch = original;
        const body = new ReadableStream({
          start(controller) {
            const signal = args[1]?.signal;
            signal?.addEventListener("abort", () => controller.error(signal.reason), { once: true });
          }
        });
        return new Response(body, { headers: response.headers, status: response.status });
      };
    });
    await enter("body");
    await page.waitForFunction(() => window.fetch.name !== "holdLoginBody");
    assert(await submit.isDisabled());
    assert(await shell.isHidden());
    await page.clock.fastForward(10100);
    await verifyAndLogout();
    await enter("touch");
    await verifyAndLogout();
    assert.deepEqual(errors, []);
    console.log("PASS Android Pixel 7 触屏登录、Enter、401/429、重复提交、断网、Cookie 受阻、超时与后台恢复");
  } finally {
    await page.close();
  }
};
