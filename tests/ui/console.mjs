import { guide } from './guide.mjs'
// A disposable server and five real agents. Never read an existing CLI profile.
import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import { existsSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createConnection } from "node:net";
import { setTimeout as wait } from "node:timers/promises";
import { chromium, firefox, webkit } from "playwright";

const root = resolve(import.meta.dirname, "../..");
const engine = process.env.AWA_TEST_BROWSER || "chromium";
const driver = new Map([["chromium", chromium], ["firefox", firefox], ["webkit", webkit]]).get(engine);
if (!driver) throw Error("Choose chromium, firefox or webkit for AWA_TEST_BROWSER");
const agent = process.env.AWA_AGENT || join(root, "artifacts/linux-x64/agent/awaconnect");
const web = process.env.AWA_WEB_ROOT || join(root, "artifacts/web/wwwroot");
const tmp = mkdtempSync(join(tmpdir(), "awa-web-"));
const flag = join(tmp, "fixture.json");
const fixture = spawn("scripts/lab", [
  // A full run on a loaded SwiftShader worker can exceed four minutes.
  // Keep per-action deadlines short. This limit only reaps an orphan fixture.
  "ui_fixture", "--ready", flag, "--seconds", "540", "--web-root", web, "--onboarding",
], {cwd: root, stdio: ["ignore", "ignore", "inherit"]});
let browser;
const until = async (label, condition, deadline = 8000) => {
  const start = Date.now();
  while (Date.now() - start < deadline) {
    if (condition()) return;
    await wait(80);
  }
  throw Error("Timed out during " + label);
};

async function exercise() {
  await until("startup", () => {
    if (fixture.exitCode !== null) throw Error("fixture exited");
    return existsSync(flag);
  }, 25000);
  const info = JSON.parse(readFileSync(flag));
  let origin = "http://127.0.0.1:" + info.web;
  let data = info.data;
  const call = (op, ...args) => {
    const result = JSON.parse(execFileSync(agent, ["--data", data, op, ...args],
      {timeout: 8000, stdio: ["ignore", "pipe", "ignore"]}));
    assert.ok(result.ok);
    return result.data;
  };
  const status = () => call("status");
  const sample = () => status().services.find(s => s.name === "WebTest");
  await until("connected fixture", () => status().sessions.length === 2);
  const original = status().sessions.map(s => s.id).sort();
  if (process.env.AWA_SUBNET_SMOKE === "1") {
    const receiver = status().id;
    data = info.publisher;
    const gateway = status().id;
    call("publish-mesh", "--name", "家庭内网", "--allow", receiver, "--subnet", "192.168.1.0/24");
    data = info.data;
    const saved = call("use", gateway, "家庭内网", "--alias", "10.230.1.0/24", "--json");
    assert.equal(saved.alias, "10.230.1.0/24");
  }
  if (process.env.AWA_ROUTING_SMOKE === "1") {
    const receiver = status().id;
    data = info.publisher;
    const gateway = status().id;
    call("publish-mesh", "--name", "家庭内网", "--allow", receiver, "--routes", "172.24.10.0/24,172.24.30.25/32");
    data = info.data;
    const entry = call("use", gateway, "家庭内网", "--json");
    call("network", "alias", entry.id, "10.230.30.25/32", "--subnet", "172.24.30.25/32", "--json");
    assert.equal(call("network","lookup",entry.id,"172.24.30.25","--json").local, "10.230.30.25");
    const primary = entry.alias ? entry.alias.replace(/0\/24$/, "25") : "172.24.10.25";
    assert.equal(call("network","lookup",entry.id,"172.24.10.25","--json").local, primary);
  }
  browser = await driver.launch(engine === "chromium" ? {args: [
    "--use-gl=angle", "--use-angle=swiftshader", "--enable-unsafe-swiftshader",
  ]} : {});
  console.log(engine, browser.version());
  const ctx = await browser.newContext({ locale: "zh-CN", viewport: {width: 1220, height: 850} });
  const page = await ctx.newPage();
  page.setDefaultTimeout(9000);
  let errors = 0, escaped = 0, sentLogin = 0;
  let blockLogout = false, dropped = 0, apiCalls = 0;
  page.on("pageerror", () => errors++);
  page.on("websocket", () => escaped++);
  await page.route("**/*", req => {
    const url = new URL(req.request().url());
    if (url.origin !== origin || url.search || url.hash) { escaped++; return req.abort(); }
    if (url.pathname === "/v1/login") sentLogin++;
    if (url.pathname === "/v1/api") {
      apiCalls++;
      if (blockLogout && req.request().postDataJSON().op === "logout") {
        dropped++;
        return req.abort("connectionfailed");
      }
    }
    return req.continue();
  });
  // AwAUI also labels the native input for IME. Only the accessibility
  // mirror owns canvas bounds and data-awaui-focused across focus changes.
  const mirror = page.locator("[data-awaui-a11y]");
  const node = (name, role = "button") =>
    mirror.getByRole(role, {name, exact: typeof name === "string"}).first();
  const ready = (name, role) => node(name, role).waitFor({state: "attached"});
  const gone = (name, role) => node(name, role).waitFor({state: "detached"});
  // The AwAUI accessibility tree mirrors canvas nodes, including nested dialogs.
  // CSS positions on the mirror are absolute canvas coordinates at any DPR.
  async function click(name, role, area = "center") {
    await ready(name, role);
    // The first mirrored frame of a dialog is 12 px below its final position.
    // On software GL this can last longer than the animation itself. A switch
    // is just 24 px high, so an old midpoint will miss it entirely.
    await page.waitForFunction(() => [...document.querySelectorAll('[role="dialog"]')].every(el => {
      const y = parseFloat(el.style.top) + parseFloat(el.style.height) / 2;
      return Math.abs(y - innerHeight / 2) <= 1;
    }));
    const checked = role === "switch" ? await node(name, role).getAttribute("aria-checked") : null;
    const [x, y, h] = await node(name, role).evaluate((el, area) => {
      const {left, top, width, height} = el.style;
      return [
        parseFloat(left) + parseFloat(width) / 2,
        parseFloat(top) + (area === "upper" ? 5 : parseFloat(height) / 2),
        parseFloat(height),
      ];
    }, area);
    if (role === "textbox") {
      assert.ok(h >= 38, `Editable area of ${name} is only ${h} px high`);
    }
    const {width, height} = page.viewportSize();
    assert.ok(x >= 0 && x < width && y >= 0 && y < height, "outside viewport " + name);
    // Give the canvas a frame at the new pointer location. A zero-time
    // move, press and release can otherwise land on the preceding modal.
    await page.mouse.move(x, y);
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => resolve())));
    await page.mouse.click(x, y, { delay: 24 });
    if (name === "关闭") await gone("关闭");
    if (role === "textbox") {
      await node(name, role).and(page.locator('[data-awaui-focused="true"]')).waitFor({state: "attached"});
    }
    if (role === "switch") {
      assert.ok(checked === "true" || checked === "false");
      await node(name, role).and(page.locator(`[aria-checked="${checked === "false"}"]`))
        .waitFor({state: "attached"});
    }
    await wait(240);
  }
  async function fill(name, value, area) {
    await click(name, "textbox", area);
    await page.keyboard.press("Control+a");
    await page.keyboard.type(value, {delay: 16});
    await wait(140);
  }
  const clean = async secret => {
    const result = await page.evaluate(value => {
      const leaked = document.body.innerText.includes(value) ||
        document.body.innerHTML.includes(value) ||
        [...document.querySelectorAll("textarea,input")].some(e => e.value?.includes(value));
      return { leaked, local: localStorage.length, session: sessionStorage.length };
    }, secret);
    assert.deepEqual(result, {leaked: false, local: 0, session: 0});
    assert.equal((await ctx.cookies()).length, 0);
    assert.equal(page.url(), origin + "/");
  };
  const observe = async value => {
    await page.evaluate(fragment => {
      let visible = false;
      const watcher = new MutationObserver(changes => {
        if (document.body.innerHTML.includes(fragment) ||
          changes.some(change => change.oldValue?.includes(fragment))) visible = true;
      });
      watcher.observe(document.body, {subtree: true, characterDataOldValue: true,
        attributeOldValue: true, childList: true});
      window.checkExposure = () => { watcher.disconnect(); return visible; };
    }, value.slice(0, 8));
  };
  const login = async (personal = false) => {
    // setViewportSize returns before the WASM canvas publishes its new bounds.
    // Confirm the centered editor belongs to this viewport before issuing a
    // time-limited code or moving the pointer.
    await page.waitForFunction(() => {
      const field = document.querySelector('[data-awaui-a11y] [role="textbox"][aria-label="一次性登录码"]');
      if (!field) return false;
      const mid = parseFloat(field.style.left) + parseFloat(field.style.width) / 2;
      return Math.abs(mid - innerWidth / 2) <= 1;
    });
    const code = call("web-code").code;
    assert.equal(code.length, 32);
    await observe(code);
    await fill("一次性登录码", code);
    await wait(400);
    await clean(code);
    await click("安全登录");
    await ready(personal ? "用一次性邀请加入" : "服务映射");
    await clean(code);
    assert.equal(await page.evaluate(() => window.checkExposure()), false);
    assert.ok(!status().webCodeId);
  };
  await page.goto(origin + "/");
  await page.locator("#boot").waitFor({state: "detached", timeout: 30000});
  await ready("安全登录");
  await fill("一次性登录码", "123");
  await click("安全登录");
  await page.getByText(/请输入本机生成的 32 位登录码/).first().waitFor({state: "attached"});
  assert.equal(sentLogin, 0);
  await login();
  console.log("login, no persistent credentials");
  if (process.env.AWA_SUBNET_SMOKE === "1") {
    const prefix = () => status().accesses.find(a => a.share.name === "家庭内网").alias;
    await page.setViewportSize({width: 1080, height: 870});
    await click("服务映射");
    await click("家庭内网");
    await click("查询虚拟 IP");
    await fill("对方内网 IP", "192.168.2.20");
    await page.getByText("请填写授权网段内的主机 IP。", {exact:true}).first().waitFor({state:"attached"});
    await fill("对方内网 IP", "192.168.1.20");
    await page.getByText("10.230.1.20", {exact:true}).first().waitFor({state:"attached"});
    await guide(page, "subnet-lookup", [
      ["复制本机访问网段","button","ne"], ["对方内网 IP","textbox","ne"], ["复制使用此 IP 访问","button","se"]
    ]);
    await page.setViewportSize({width: 1080, height: 1060});
    await click("检查并启动");
    await click("设置访问网段");
    await fill("自选虚拟网段","10.240.1.0/24");
    await guide(page, "subnet-alias", [
      "换一个虚拟网段", ["自选虚拟网段","textbox","ne"], "使用此网段", ["恢复原内网地址","button","ne"]
    ]);
    await click("换一个虚拟网段");
    await until("replace alias", () => prefix() === "10.231.1.0/24");
    await click("设置访问网段");
    await fill("自选虚拟网段","10.240.1.0/24");
    await click("使用此网段");
    await until("custom alias", () => prefix() === "10.240.1.0/24");
    await click("设置访问网段");
    await click("恢复原内网地址");
    await until("restore original", () => !prefix());
    await click("改用虚拟网段");
    await click("自动选择虚拟网段");
    await until("automatic alias", () => prefix() === "10.230.1.0/24");
    await ready("复制网卡参数");
    assert.equal(errors + escaped, 0);
    console.log("Subnet lookup, saved aliases, automatic and original routes passed");
    return;
  }
  if (process.env.AWA_ROUTING_SMOKE === "1") {
    await page.setViewportSize({width: 1120, height: 1190});
    await wait(650);
    await click("添加映射");
    await click("点对网访问");
    await fill("网络名称","Home LAN");
    await fill("本机可路由的私有网段","172.24.10.0/24, 172.24.30.25/32");
    await ready("移除 172.24.30.25/32");
    await guide(page,"lan-routes",[
      ["本机可路由的私有网段","textbox"], ["从本机路由选择","button","ne"], "高级选项"
    ]);
    await page.setViewportSize({width: 1120, height: 1600});
    await wait(650);
    await click("高级选项");
    await click("保留源 IP");
    await click("按协议号");
    await fill("允许的协议号","1,6,17,47");
    await guide(page,"lan-policy",[
      ["保留源 IP","button","ne"],"按协议号",["允许的协议号","textbox","ne"],["允许内网主动访问","switch","se"]
    ]);
    await click("允许内网主动访问","switch");
    await click("网关地址");
    await gone("允许的协议号","textbox");
    await click("关闭");
    await page.setViewportSize({width: 1080, height: 1060});
    await wait(650);
    await click("服务映射");
    await click("家庭内网");
    await click("查询虚拟 IP");
    await fill("对方内网 IP", "172.24.30.25");
    await page.getByText("10.230.30.25",{exact:true}).first().waitFor({state:"attached"});
    await guide(page,"lan-lookup",[["对方内网 IP","textbox","ne"],["复制使用此 IP 访问","button","se"],"检查并启动"]);
    await click("检查并启动");
    await ready("设置访问网段");
    await ready("改用虚拟网段");
    assert.equal(errors + escaped, 0);
    console.log("Multiple subnets, custom routing controls, per-prefix aliases and lookup passed");
    return;
  }
  if (process.env.AWA_NETWORK_SMOKE === "1") {
    await guide(page,'advanced-home',['添加映射','我的设备','偏好设置'])
    await guide(page,'dashboard')
    const capture = async key => {
      const targets={
        preset:['远程桌面',['应用名称','textbox']],
        stack:['双栈','双栈与发现',['MTU（选填）','textbox']],
        network:[['本机可路由的私有网段','textbox']],
        peer:[/^(连接此设备|查看共享)$/],
        catalog:['一键连接']
      }
      await guide(page,'advanced-'+key,targets[key]||[])
      if (process.env.AWA_SMOKE_DIR) {
        await wait(400);
        await page.screenshot({path:join(process.env.AWA_SMOKE_DIR, key + ".png")});
      }
    };
    await click("添加映射");
    await click("应用预设");
    await ready("应用名称", "textbox");
    await capture("preset");
    await click("远程桌面");
    await click("关闭");
    await click("添加映射");
    await click("点对网访问");
    await ready("本机可路由的私有网段", "textbox");
    await capture("network");
    await click("关闭");
    if (process.env.AWA_GUIDE_DIR) {
      const size = page.viewportSize();
      await page.setViewportSize({width: 1210, height: 1120});
      await click("添加映射");
      await click("双机组网");
      await click("高级选项");
      await click("双栈与发现");
      await capture("stack");
      await click("关闭");
      await page.setViewportSize(size);
    }
    await click("我的设备");
    await ready("查看身份");
    await wait(450);
    await click("家庭服务器");
    await ready("设备详情","dialog");
    await capture("peer");
    await click(/^(连接此设备|查看共享)$/);
    await ready("可用服务", "dialog");
    await ready("一键连接");
    await capture("catalog");
    await click("一键连接");
    await ready("本地访问", "dialog");
    assert.ok(status().accesses.some(a => a.share.name === "导入测试" && a.bound));
    assert.equal(errors + escaped, 0);
    console.log("Virtual network, app presets, private catalog and one-click binding passed");
    return;
  }
  data = info.publisher;
  const service = status().services.find(s => s.name === "导入测试");
  const shareCode = call("export", "--id", service.id).code;
  data = info.data;
  const imported = () => status().accesses.find(a => a.share.mapping === service.id);
  await click("添加映射");
  await click("访问其他设备");
  await ready("导入共享码", "dialog");
  const preview = async value => {
    await click("共享码", "textbox");
    await page.keyboard.press("Control+a");
    await page.keyboard.insertText(value);
    await wait(200);
    await click("检查共享码");
  };
  await preview(shareCode.slice(0, 20) + " " + shareCode.slice(20));
  await page.getByText(/共享码无效/).first().waitFor({state: "attached"});
  const foreign = JSON.parse(Buffer.from(shareCode.slice(5), "base64url"));
  foreign.instance = "0".repeat(64);
  await preview("awa1." + Buffer.from(JSON.stringify(foreign)).toString("base64url"));
  await page.getByText(/实例指纹不匹配/).first().waitFor({state: "attached"});
  await preview(shareCode);
  await ready("设置本地访问", "dialog");
  assert.equal(imported(), undefined);
  await click("开始监听");
  await ready("本地访问", "dialog");
  await until("new local listener", () => !!imported()?.bound);
  const actual = imported();
  assert.match(actual.bound, /^127\.0\.0\.1:[1-9][0-9]*$/);
  const response = await new Promise((resolve, reject) => {
    const stream = createConnection(Number(actual.bound.split(":")[1]), "127.0.0.1");
    const parts = [];
    stream.setTimeout(8000, () => stream.destroy(new Error("mapping timed out")));
    stream.on("data", chunk => parts.push(chunk));
    stream.on("error", reject);
    stream.on("end", () => resolve(Buffer.concat(parts).toString()));
    stream.end("from the browser mapping");
  });
  assert.equal(response, "from the browser mapping");
  await click("删除");
  await ready("删除映射", "dialog");
  await click("删除");
  await until("remove local mapping", () => !imported());
  await gone("删除映射", "dialog");
  await until("original sessions", () => status().sessions.length === 2);
  assert.deepEqual(status().sessions.map(s => s.id).sort(), original);
  console.log("share preview, instance check, loopback listener, exact echo and removal");
  await click("服务映射");
  // The overview and the complete list both contain buttons named after
  // the mappings. Wait for a control unique to the destination page.
  await ready("我的访问");
  for (const item of ["开发环境", "远程终端", "文件服务"]) {
    await click(item);
    await ready("本地访问", "dialog");
    await click("访问诊断");
    await ready("访问诊断", "dialog");
    await click("返回本地访问");
    // Both dialogs expose the same close button at different coordinates.
    await ready("本地访问", "dialog");
    await click("关闭");
  }
  assert.equal(status().sessions.length, 2);
  assert.equal(status().attempts.length, 2);
  console.log("passive access diagnostics on direct, relayed and unused routes");
  await click("当前连接");
  await click("筛选加密中继");
  await ready("清除筛选");
  assert.equal(await page.getByRole("button",{name:"断开此连接"}).count(), 1);
  await click("查看连接详情 · 远程终端");
  await ready("连接详情", "dialog");
  await click("关闭");
  await click("清除筛选");
  await gone("清除筛选");
  assert.equal(await page.getByRole("button",{name:"断开此连接"}).count(), 2);
  await click("查看连接详情 · 开发环境");
  await ready("连接详情", "dialog");
  await click("关闭");
  await click("添加映射");
  await ready("添加映射", "dialog");
  await click("共享本机服务");
  await ready("共享本机服务", "dialog");
  await ready("两端端口一致", "switch");
  assert.equal(await node("两端端口一致", "switch").getAttribute("aria-checked"), "false");
  await fill("服务名称", "WebTest");
  await fill("固定目标地址", "127.0.0.1:0");
  await click("保存为私有");
  await page.getByText(/请输入带端口的本机或私有网络 IP 地址/).first().waitFor({state: "attached"});
  await ready("共享本机服务", "dialog");
  assert.ok(!sample());
  await fill("固定目标地址", "127.0.0.1:8123", "upper");
  await click("两端端口一致", "switch");
  await click("保存为私有");
  await until("private service", () => !!sample());
  await gone("共享本机服务", "dialog");
  assert.deepEqual(sample().allow, []);
  assert.equal(sample().target, "127.0.0.1:8123");
  assert.equal(sample().protocol, "tcp");
  assert.equal(sample().samePort, true);
  await click("服务映射");
  await ready("我的访问");
  await click("对外共享");
  await gone("开发环境");
  await click("WebTest");
  await click("管理访问权限");
  await ready("两端端口一致", "switch");
  assert.equal(await node("两端端口一致", "switch").getAttribute("aria-checked"), "true");
  await click("两端端口一致", "switch");
  await click(/^允许 家庭服务器 .+ 访问$/, "switch");
  await fill("授权时长（分钟）", "15");
  await click("保存权限");
  await ready("共享码", "dialog");
  assert.deepEqual(sample().allow, [status().devices.find(d => d.name === "家庭服务器").id]);
  assert.equal(!!sample().samePort, false);
  assert.ok(sample().expires - status().now > 850 && sample().expires - status().now <= 900);
  const revision = sample().revision;
  await click("关闭");
  await click("WebTest");
  await click("管理访问权限");
  await ready("管理访问权限", "dialog");
  call("permit", "--id", sample().id);
  const revoked = sample().revision;
  assert.equal(revoked, revision + 1);
  assert.deepEqual(sample().allow, []);
  await wait(1350); // background refresh must not update the form's precondition
  await click("保存权限");
  await wait(450);
  assert.deepEqual(sample().allow, []);
  assert.equal(sample().revision, revoked);
  await ready("管理访问权限", "dialog");
  await click("关闭");
  console.log("a stale form cannot restore a locally revoked grant");
  await click("WebTest");
  await click("管理访问权限");
  await click(/^允许 家庭服务器 .+ 访问$/, "switch");
  await click("保存权限");
  await ready("共享码", "dialog");
  await click("关闭");
  await click("WebTest");
  await click("管理访问权限");
  await click(/^允许 家庭服务器 .+ 访问$/, "switch");
  await click("保存权限");
  await until("deny", () => sample().revision === revoked + 2);
  await gone("管理访问权限", "dialog");
  assert.deepEqual(sample().allow, []);
  await click("WebTest");
  await click("停用");
  await ready("停用映射", "dialog");
  await click("停用");
  await until("disable", () => !sample().enabled);
  await gone("停用映射", "dialog");
  await click("WebTest");
  await click("启用");
  await until("enable", () => sample().enabled);
  await gone("共享服务", "dialog");
  await click("WebTest");
  await click("删除");
  await ready("删除映射", "dialog");
  await click("删除");
  await until("delete", () => !sample());
  await gone("删除映射", "dialog");
  console.log("validation, private service, ACL grant & revoke, disable, enable, delete");
  await click("诊断日志");
  await click("UDP 详情");
  await ready("本机 UDP 丢弃", "dialog");
  assert.deepEqual(status().udpDrops, {oversized: 1, capacity: 0, expired: 0, closed: 0});
  await page.getByText(/单条 UDP 载荷/).first().waitFor({state: "attached"});
  await click("关闭");
  await gone("本机 UDP 丢弃", "dialog");
  console.log("local UDP drop reason matches the rejected datagram");
  await click("预览诊断");
  await ready("脱敏诊断内容", "textbox");
  await click("关闭");
  await gone("脱敏诊断内容", "textbox");
  await click("偏好设置");
  await click("版本信息");
  await ready("版本信息", "dialog");
  // Capture only this action in the disposable test page. Do not access
  // the user's clipboard or grant clipboard permissions to the origin.
  await page.evaluate(() => {
    Object.defineProperty(navigator.clipboard, "writeText", {
      configurable: true, value: async value => { window.versionCopy = value; },
    });
  });
  await click("复制版本信息");
  const versionCopy = await page.evaluate(() => {
    const value = window.versionCopy;
    delete navigator.clipboard.writeText;
    delete window.versionCopy;
    return value;
  });
  const versions = JSON.parse(readFileSync(join(root, "src/UI/packages.lock.json"))).dependencies["net11.0"];
  const lines = versionCopy.split("\n");
  assert.equal(lines.length, 5);
  assert.deepEqual(lines.slice(0, 4), [
    "AwaConnect " + status().version,
    "AwAUI " + versions["AwAUI.UI"].resolved,
    "AwAUI.Arc.Primitives " + versions["AwAUI.Arc.Primitives"].resolved,
    "Agent " + status().version,
  ]);
  assert.match(lines[4], /^Browser · (?:Software|GPU \(WebGL2?\))$/);
  await click("关闭");
  console.log("version details match lock and report live renderer", lines[4]);
  await click("减少动效", "switch");
  await click("退出登录");
  await ready("安全登录");
  await page.setViewportSize({width: 390, height: 844});
  await login();
  await click("服务映射");
  await ready("我的访问");
  await click("开发环境");
  await ready("本地访问", "dialog");
  await click("访问诊断");
  await ready("访问诊断", "dialog");
  await click("返回本地访问");
  await ready("本地访问", "dialog");
  await click("关闭");
  await click("当前连接");
  await ready("断开此连接");
  await click("查看连接详情 · 开发环境");
  await ready("连接详情", "dialog");
  await click("关闭");
  await click("添加");
  await ready("添加映射", "dialog");
  await click("关闭");
  call("web-lock");
  await ready("安全登录");
  assert.equal(sentLogin, 2);
  assert.equal(errors, 0);
  assert.equal(escaped, 0);
  assert.deepEqual(status().sessions.map(s => s.id).sort(), original);
  console.log("diagnostics, logout, mobile, native web-lock, same two sessions, no external requests");

  // A lost logout reply must forget the local credential and stop polling.
  await page.setViewportSize({width: 1120, height: 900});
  await login();
  await click("偏好设置");
  blockLogout = true;
  await click("退出登录");
  await ready("安全登录");
  assert.equal(dropped, 1);
  blockLogout = false;
  const afterLoss = apiCalls;
  await wait(1800);
  assert.equal(apiCalls, afterLoss);
  call("web-lock");
  await login();
  await click("服务映射");
  await ready("我的访问");
  await click("开发环境");
  await ready("本地访问", "dialog");
  await page.evaluate(() => {
    const wall = Date.now;
    Date.now = () => wall() + 901000;
  });
  await ready("安全登录");
  await gone("本地访问", "dialog");
  await gone("服务映射");
  call("web-lock");
  console.log("no polling after failed logout, local expiry clears an open mapping");

  // Start from an unpaired profile. A preview alone cannot enroll a device.
  data = info.unpaired;
  origin = "http://127.0.0.1:" + info.extra;
  await page.setViewportSize({width: 1120, height: 900});
  await page.goto(origin + "/");
  await page.locator("#boot").waitFor({state: "detached", timeout: 30000});
  await login(true);
  await ready("独立配对");
  await click("用一次性邀请加入");
  const invite = JSON.parse(readFileSync(info.ticket));
  await observe(invite.token);
  const selectInvitation = async bytes => {
    const [chooser] = await Promise.all([
      page.waitForEvent("filechooser"),
      click("选择邀请文件"),
    ]);
    await chooser.setFiles({name: "local.awainvite", mimeType: "application/json", buffer: bytes});
  };
  await selectInvitation(Buffer.alloc(8193, 65));
  await page.getByText(/无法读取邀请/).first().waitFor({state:"attached"});
  assert.equal(status().phase, "unpaired");
  await selectInvitation(Buffer.from('{"version":1,' + JSON.stringify(invite).slice(1)));
  await page.getByText(/邀请无效/).first().waitFor({state:"attached"});
  assert.equal(status().phase, "unpaired");
  await selectInvitation(readFileSync(info.ticket));
  await ready("核对中心身份", "dialog");
  assert.equal(status().phase, "unpaired");
  await clean(invite.token);
  await click("取消");
  await gone("核对中心身份", "dialog");
  await click("用一次性邀请加入");
  await click("邀请内容", "textbox");
  await page.keyboard.insertText(JSON.stringify(invite));
  await wait(500);
  await clean(invite.token);
  await click("检查邀请");
  await ready("核对中心身份", "dialog");
  assert.equal(await page.evaluate(() => window.checkExposure()), false);
  assert.equal(status().phase, "unpaired");
  await click("我已在中心主机核对完整指纹", "switch");
  await click("提交登记");
  await until("pending", () => status().phase === "pending");
  assert.equal(status().center.instance, info.fingerprint);
  await ready("核对指纹");
  await clean(invite.token);
  assert.equal(sentLogin, 5);
  assert.equal(errors, 0);
  assert.equal(escaped, 0);
  console.log("bounded file picker, duplicate fields refused, masked paste, local preview, pending approval");
}

try {
  await exercise();
} finally {
  await browser?.close();
  rmSync(flag, {force:true});
  try { await until("shutdown", () => fixture.exitCode !== null, 7000); }
  catch { fixture.kill("SIGTERM"); }
  rmSync(tmp, {recursive:true, force:true});
}
