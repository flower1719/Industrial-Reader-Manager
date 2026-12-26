// Node.js 22+，只使用本机回环、临时 SQLite 和模拟读码器。
// node tests/Smoke-Sse.cjs publish/win-x64-v1.3.9 [--heartbeat]
// node tests/Smoke-Sse.cjs src/ReaderCollector.Host/bin/Debug/net10.0/ReaderCollector.Host.dll
"use strict";

const assert = require("node:assert/strict");
const { spawn } = require("node:child_process");
const { randomUUID } = require("node:crypto");
const { once } = require("node:events");
const fs = require("node:fs");
const net = require("node:net");
const os = require("node:os");
const path = require("node:path");
const { setTimeout: delay } = require("node:timers/promises");
const checkHeartbeat = process.argv.includes("--heartbeat");

async function withHost(run) {
  assert(process.argv[2], "请指定发布目录、Host.exe 或 Host.dll");
  const input = fs.realpathSync(process.argv[2]);
  const file = fs.statSync(input).isDirectory()
    ? fs.realpathSync(path.join(input, "ReaderCollector.Host.exe")) : input;
  const dll = /\.dll$/i.test(file);
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) =>
    !/^(Collector|SqlServerSink|Kestrel|ASPNETCORE_|DOTNET_|Logging|Urls)/i.test(key)));
  const root = fs.realpathSync(os.tmpdir());
  const work = fs.mkdtempSync(path.join(root, "ReaderCollector-Sse-"));
  const logs = [];
  let host, closed;
  try {
    host = spawn(dll ? "dotnet" : file, [
      ...(dll ? [file] : []), "--urls=http://127.0.0.1:0", `--Collector:BaseDirectory=${work}`,
      "--SqlServerSink:Enabled=false", "--Collector:IngestDedupWindowSeconds=0",
      "--Logging:LogLevel:Default=Warning", "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information",
      "--Logging:LogLevel:Microsoft.AspNetCore.Server.Kestrel=Warning"
    ], { cwd: work, env, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
    closed = new Promise(resolve => host.once("close", resolve));
    const baseURL = await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("等待本机 Host 启动超时")), 20000);
      host.once("error", reject);
      host.once("close", code => {
        clearTimeout(timer);
        reject(new Error(`Host 提前退出，退出码 ${code}`));
      });
      let startup = "";
      host.stderr.setEncoding("utf8").on("data", chunk => logs.push(chunk));
      host.stdout.setEncoding("utf8").on("data", chunk => {
        logs.push(chunk);
        startup = (startup + chunk).slice(-8192);
        const match = startup.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)\s/);
        if (match) {
          clearTimeout(timer);
          resolve(match[1]);
        }
      });
    });
    await run(baseURL, work);
    assert.equal(host.exitCode, null, "测试期间 Host 异常退出");
  } finally {
    if (host?.pid && host.exitCode === null && host.signalCode === null) host.kill();
    await closed;
    assert.equal(fs.realpathSync(work), work);
    assert.equal(path.dirname(work), root);
    assert(path.basename(work).startsWith("ReaderCollector-Sse-"));
    fs.rmSync(work, { recursive: true, maxRetries: 5, retryDelay: 100 });
    const faults = logs.join("").split(/\r?\n/).filter(line => /Kestrel\[13\]|DisposeAsync/i.test(line));
    assert.equal(faults.length, 0, `Host 日志出现 ${faults.length} 行异常：${faults.slice(0, 4).join("\n")}`);
  }
}

async function exercise(baseURL, work) {
  const deviceId = "SSE_LOCAL";
  const codes = Array.from({ length: 30 }, (_, i) => "PANEL-" + String(i + 1).padStart(2, "0"));
  let cookie, reader, streamFailure;
  const server = net.createServer(socket => {
    reader = socket;
    socket.setNoDelay(true);
    socket.on("error", err => { streamFailure = err; });
  });
  server.maxConnections = 1;

  async function api(endpoint, data) {
    const response = await fetch(`${baseURL}/api/${endpoint}`, {
      method: data ? "POST" : "GET", redirect: "error", signal: AbortSignal.timeout(8000),
      headers: { ...(cookie && { cookie }), ...(data && { "Content-Type": "application/json" }) },
      body: data && JSON.stringify(data)
    });
    assert(response.ok, `${endpoint} HTTP ${response.status}`);
    if (endpoint === "auth/init") {
      cookie = response.headers.get("set-cookie")?.split(";")[0];
      assert(cookie?.startsWith("rc_session="), "未建立临时会话");
    }
    return response.json();
  }

  async function until(label, condition, timeoutMs = 8000) {
    const deadline = Date.now() + timeoutMs;
    do {
      if (streamFailure) throw streamFailure;
      if (await condition()) return;
      await delay(25);
    } while (Date.now() < deadline);
    throw new Error("等待超时：" + label);
  }
  const clients = count => until(`活跃 SSE 订阅数为 ${count}`, async () =>
    (await api("health")).activeSseClients === count);

  async function subscribe(filter = "") {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 8000);
    const response = await fetch(`${baseURL}/api/logs/stream${filter}`, {
      headers: { cookie, Accept: "text/event-stream" }, signal: controller.signal, redirect: "error"
    }).finally(() => clearTimeout(timeout));
    assert.equal(response.status, 200);
    assert.match(response.headers.get("content-type"), /^text\/event-stream/i);
    const received = [];
    const body = response.body.getReader();
    const decoder = new TextDecoder();
    let closing = false;
    let heartbeatSeen = false;
    const reading = (async () => {
      let partial = "";
      while (true) {
        const { value, done } = await body.read();
        if (done) break;
        const lines = (partial + decoder.decode(value, { stream: true })).split(/\r?\n/);
        partial = lines.pop();
        for (const line of lines) {
          if (line.trim() === ": keepalive") heartbeatSeen = true;
          if (!line.startsWith("data:")) continue;
          const event = JSON.parse(line.slice(5));
          if (event.deviceId === deviceId && event.kind === "BARCODE") received.push(event.barcode);
        }
      }
      if (!closing) throw new Error("SSE 在客户端关闭前意外结束");
    })().catch(err => {
      streamFailure = err;
    });
    async function close() {
      if (closing) return;
      closing = true;
      // Cancel the active stream reader directly, including after a long idle period.
      let timer;
      try {
        await Promise.race([
          Promise.all([body.cancel(), reading]),
          new Promise((_, reject) => {
            timer = setTimeout(() => reject(new Error("关闭 SSE 响应流超时")), 4000);
          })
        ]);
      } finally {
        clearTimeout(timer);
        controller.abort();
      }
    }
    return { received, sawHeartbeat: () => heartbeatSeen, close };
  }

  let background;
  try {
    const health = await api("health");
    assert(health.databaseHealthy && !health.sqlServerEnabled && health.totalDevices === 0);
    assert.equal(health.activeSseClients, 0);
    await api("auth/init", { accessKey: randomUUID() });
    const config = await api("database/config");
    assert.equal(config.sqlServerEnabled, false);
    assert.equal(path.resolve(config.sqliteDatabasePath), path.join(work, "data", "collector.db"));
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    await api("devices", {
      deviceId, deviceName: "SSE 回环模拟", protocolKey: "Generic.TcpClient",
      host: "127.0.0.1", port: server.address().port, isEnabled: true,
      tailDelimiter: "\\r\\n", encodingName: "ASCII", frameTimeoutMs: 50,
      dedupWindowSeconds: 0, ignoreNoRead: true, noReadTokens: "NoRead,NR", traceType: "TrackIn"
    });
    await until("回环模拟读码器连接", () => reader?.writable);

    background = await subscribe();
    await clients(1);
    if (checkHeartbeat) {
      // The same subscription must still deliver all codes after an idle heartbeat.
      await until("收到空闲心跳", background.sawHeartbeat, 25000);
      await clients(1);
      console.log("PASS 收到空闲心跳，继续使用原订阅接收模拟码");
    }
    for (const [index, code] of codes.entries()) {
      // 轮换空闲时断开、发送中断开和收到事件后断开，后台全量订阅始终保留。
      const transient = await subscribe(index % 2 ? `?deviceId=${deviceId}` : "");
      try {
        await clients(2);
        if (index % 3 !== 0) reader.write(code + "\r\n", "ascii");
        if (index % 3 === 2) await until(`重连后收到 ${code}`, () => transient.received.includes(code));
      } finally {
        await transient.close();
      }
      await clients(1);
      if (index % 3 === 0) reader.write(code + "\r\n", "ascii");
    }

    await until("后台订阅收齐模拟码", () => background.received.length >= codes.length);
    assert.deepEqual(background.received, codes);
    let history;
    await until("SQLite 保存全部模拟码", async () => {
      history = await api(`logs/barcodes?deviceId=${deviceId}&pageSize=100`);
      return history.totalCount >= codes.length;
    });
    assert.equal(history.totalCount, codes.length);
    assert.deepEqual(history.items.map(item => item.barcode).sort(), codes);
    await background.close();
    background = null;
    await clients(0);
    await api(`devices/${deviceId}/disable`, {});
    const final = await api("health");
    assert(final.databaseHealthy && !final.sqlServerEnabled && final.pendingFallbackCount === 0);
    assert.equal(final.activeSseClients, 0);
    if (streamFailure) throw streamFailure;
  } finally {
    await background?.close();
    reader?.destroy();
    if (server.listening) await new Promise(resolve => server.close(resolve));
  }
}

withHost(exercise).then(() => {
  console.log("PASS SSE 断开重连 30 次，后台接收 30/30，SQLite 入库 30/30，活跃订阅归零，无 Kestrel[13] 或 DisposeAsync 异常");
}).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
