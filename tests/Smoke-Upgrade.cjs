// Node.js 22+，用同一份临时 SQLite 验证两个本机发布包之间的升级。
// node tests/Smoke-Upgrade.cjs publish/win-x64-v1.3.8 publish/win-x64-v1.3.9
"use strict";

const assert = require("node:assert/strict");
const { spawn } = require("node:child_process");
const { randomUUID } = require("node:crypto");
const { once } = require("node:events");
const fs = require("node:fs");
const http = require("node:http");
const net = require("node:net");
const os = require("node:os");
const path = require("node:path");
const { setTimeout: delay } = require("node:timers/promises");

const loopback = "127.0.0.1";
const settings = {
  sqlServerEnabled: false, sqlServerHost: "", sqlServerTableName: "dbo.UPGRADE_LOCAL",
  globalIngestDedupWindowSeconds: 47, sqlServerDedupWindowSeconds: 17,
  sqlServerBatchSize: 73, sqlServerBatchFlushIntervalMs: 200,
  sqlServerCommandTimeoutSeconds: 10, sqliteRetentionDays: 30, logRetentionDays: 7
};

function localPath(input) {
  const absolute = path.resolve(input);
  assert(!absolute.startsWith("\\\\"), "请使用本地路径");
  const resolved = fs.realpathSync(absolute);
  assert(!resolved.startsWith("\\\\"), "解析后的路径必须在本机");
  return resolved;
}

function checkFields(actual, expected) {
  for (const [key, value] of Object.entries(expected)) {
    assert.equal(actual[key], value, "字段不匹配 " + key);
  }
}

async function until(label, condition) {
  const deadline = Date.now() + 10000;
  do {
    if (await condition()) return;
    await delay(50);
  } while (Date.now() < deadline);
  throw new Error("等待超时：" + label);
}

// 每次启动使用独立的会话。直连本机端口，不使用环境代理或跟随重定向。
function createApi(port) {
  let cookie;
  return async (endpoint, body, method = body ? "POST" : "GET") => {
    const req = http.request({
      host: loopback, port, path: "/api/" + endpoint, method,
      agent: false, signal: AbortSignal.timeout(8000),
      headers: { ...(cookie && { cookie }), ...(body && { "Content-Type": "application/json" }) }
    });
    const response = once(req, "response");
    req.end(body && JSON.stringify(body));
    const [res] = await response;
    let text = "";
    res.setEncoding("utf8");
    for await (const chunk of res) text += chunk;
    assert.equal(res.statusCode, endpoint === "devices" ? 201 : 200, endpoint + " HTTP " + res.statusCode);
    if (endpoint === "auth/init" || endpoint === "auth/login") {
      cookie = res.headers["set-cookie"]?.[0]?.split(";")[0];
      assert(cookie?.startsWith("rc_session="), "未获得临时登录会话");
    }
    return JSON.parse(text);
  };
}

async function withHost(exe, work, run) {
  // 白名单隔离现场配置，两个版本都只从新建工作目录读取配置与数据。
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) =>
    /^(SystemRoot|windir|SystemDrive|ComSpec|PROCESSOR_ARCHITECTURE)$/i.test(key)));
  env.TEMP = env.TMP = work;
  const host = spawn(exe, [
    "--urls=http://127.0.0.1:0", "--contentRoot=" + work, "--Collector:BaseDirectory=" + work,
    "--SqlServerSink:Enabled=false", "--SqlServerSink:ConnectionString=",
    "--Logging:LogLevel:Default=Warning", "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information"
  ], { cwd: work, env, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
  const closed = new Promise(resolve => host.once("close", resolve));
  let timer;
  try {
    const port = await new Promise((resolve, reject) => {
      let output = "";
      timer = setTimeout(() => reject(new Error("Host 启动超时")), 20000);
      host.once("error", reject);
      host.once("close", code => reject(new Error("Host 提前退出 " + code + "\n" + output)));
      for (const stream of [host.stdout, host.stderr]) {
        stream.setEncoding("utf8").on("data", chunk => {
          output = (output + chunk).slice(-8192);
          const match = output.match(/Now listening on: http:\/\/127\.0\.0\.1:(\d+)\s/);
          if (match) resolve(Number(match[1]));
        });
      }
    });
    clearTimeout(timer);
    await run(createApi(port));
    assert(host.exitCode === null && host.signalCode === null, "Host 在测试期间异常退出");
  } finally {
    clearTimeout(timer);
    if (host.pid && host.exitCode === null && host.signalCode === null) host.kill();
    await closed; // 旧版进程与管道完全关闭后才可启动新版或删除工作目录。
  }
}

async function main() {
  assert.equal(process.argv.length, 4, "请依次指定旧版和新版发布目录");
  const [oldExe, newExe] = process.argv.slice(2).map(dir =>
    localPath(path.join(dir, "ReaderCollector.Host.exe")));
  assert.notEqual(oldExe, newExe, "两次启动必须使用不同的发布包");
  const root = localPath(os.tmpdir());
  const work = fs.mkdtempSync(path.join(root, "ReaderCollector-Upgrade-"));
  const created = fs.lstatSync(work, { bigint: true });
  const db = path.join(work, "data", "collector.db");
  function verifyWork() {
    assert.equal(path.dirname(work), root);
    assert(path.basename(work).startsWith("ReaderCollector-Upgrade-"));
    assert.equal(localPath(work), work);
    const current = fs.lstatSync(work, { bigint: true });
    assert(current.isDirectory() && current.dev === created.dev && current.ino === created.ino);
  }
  let reader;
  const server = net.createServer(socket => {
    reader = socket;
    socket.on("error", () => socket.destroy());
    socket.resume();
  });
  server.maxConnections = 1;
  try {
    verifyWork();
    assert.deepEqual(fs.readdirSync(work), []);
    server.listen(0, loopback);
    await once(server, "listening");
    const credentials = { accessKey: randomUUID() };
    const device = {
      deviceId: "UPGRADE_LOCAL", deviceName: "升级回环模拟", networkZone: "本机测试区",
      protocolKey: "Generic.TcpClient", host: loopback, port: server.address().port,
      tailDelimiter: "\\r\\n", encodingName: "ASCII", frameTimeoutMs: 50,
      dedupWindowSeconds: 75, ignoreNoRead: true, noReadTokens: "NoRead,NR",
      traceType: "TrackOut", mainEqpId: "LOCAL01", remark: "升级前写入"
    };
    const route = "devices/" + device.deviceId;
    const query = "logs/barcodes?deviceId=" + device.deviceId;
    let original, oldDevice;
    for (const exe of [oldExe, newExe]) {
      const upgraded = exe === newExe;
      verifyWork();
      if (upgraded) assert.equal(localPath(db), db);
      await withHost(exe, work, async api => {
        checkFields(await api("health"), {
          databaseHealthy: true, sqlServerEnabled: false, totalDevices: upgraded ? 1 : 0
        });
        checkFields(await api("auth/status"), { initialized: upgraded, authenticated: false });
        await api(upgraded ? "auth/login" : "auth/init", credentials);
        const config = await api("database/config");
        assert.equal(path.resolve(config.sqliteDatabasePath), db);
        assert.equal(localPath(db), db);
        checkFields(config, {
          sqlServerEnabled: false, sqlServerHost: "", sqlServerUsingCustomConnectionString: false
        });
        if (upgraded) {
          checkFields(config, settings);
          const migrated = await api(route);
          checkFields(migrated, { ...device, isEnabled: false });
          if ("firstConnectedAt" in migrated && !("firstConnectedAt" in oldDevice)) {
            // Legacy devices have no authoritative timestamps, even when they have recent barcode records.
            checkFields(migrated, { firstConnectedAt: null, lastConnectedAt: null, lastDisconnectedAt: null });
          }
          const before = await api(query);
          assert.equal(before.totalCount, 1);
          assert.deepEqual(before.items, [original], "新版未读回旧版原始采码记录");
          await api(route + "/enable", {});
        } else {
          checkFields(await api("database/config", settings, "PUT"), settings);
          await api("devices", { ...device, isEnabled: true });
        }
        checkFields(await api(route), { ...device, isEnabled: true });
        await until("模拟读码器连接", () => reader?.writable);
        const code = upgraded ? "PANEL-NEW" : "PANEL-OLD";
        reader.write(code + "\r\n", "ascii");
        let history;
        await until("SQLite 写入 " + code, async () => {
          history = await api(query);
          return history.items.some(item => item.barcode === code);
        });
        assert.equal(history.totalCount, upgraded ? 2 : 1);
        const record = history.items.find(item => item.barcode === code);
        checkFields(record, { deviceId: device.deviceId, networkZone: device.networkZone, isNoRead: false });
        assert(record.eventUuid);
        if (upgraded) {
          assert.notEqual(record.eventUuid, original.eventUuid);
          assert.deepEqual(history.items.find(item => item.eventUuid === original.eventUuid), original);
        } else {
          original = record;
        }
        await api(route + "/disable", {});
        await until("模拟读码器断开", () => reader.destroyed);
        const stopped = await api(route);
        checkFields(stopped, { ...device, isEnabled: false });
        if (!upgraded) oldDevice = stopped;
        if ("firstConnectedAt" in stopped) {
          assert(stopped.firstConnectedAt && stopped.lastConnectedAt);
          assert.equal(stopped.lastDisconnectedAt, null);
          const [exported] = await api("devices/export");
          for (const field of ["firstConnectedAt", "lastConnectedAt", "lastDisconnectedAt"]) {
            assert(!(field in exported), "连接历史不应写入导出配置");
          }
        }
        checkFields(await api("health"), {
          databaseHealthy: true, sqlServerEnabled: false, pendingFallbackCount: 0, totalDevices: 1
        });
      });
      console.log(upgraded ? "PASS 新版沿用旧密钥、设置和设备，保留旧码并成功写入新码" :
        "PASS 旧版完成配置和采码，设备已停用，进程已退出");
    }
  } finally {
    reader?.destroy();
    if (server.listening) await new Promise(resolve => server.close(resolve));
    verifyWork();
    fs.rmSync(work, { recursive: true, maxRetries: 5, retryDelay: 100 });
  }
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
