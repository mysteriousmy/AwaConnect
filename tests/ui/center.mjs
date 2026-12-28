import { guide } from './guide.mjs'
// Short round trip against the actual embedded UI and a disposable local agent.
import { strict as assert } from 'node:assert'
import { execFileSync, spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtempSync, rmSync } from 'node:fs'
import { createServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as pause } from 'node:timers/promises'
import { chromium, firefox, webkit } from 'playwright'

const root = resolve(import.meta.dirname, '../..')
const server = process.env.AWA_SERVER_EXE || join(root, 'artifacts/linux-x64/server/awaconnect-server')
const agent = process.env.AWA_AGENT || join(root, 'artifacts/linux-x64/agent/awaconnect')
const folder = mkdtempSync(join(tmpdir(), 'awa-admin-'))
const state = join(folder, 'center')
const local = join(folder, 'agent')
const admin = (...args) => execFileSync(server, [...args, '--data', state], { encoding: 'utf8' }).trim()
const peer = (...args) => JSON.parse(execFileSync(agent, ['--data', local, ...args], { encoding: 'utf8' })).data
const children = []
const run = (exe, args) => children.push(spawn(exe, args, { stdio: ['ignore','ignore','inherit'] }))
async function port() {
  const socket = createServer()
  socket.listen(0, '127.0.0.1')
  await once(socket, 'listening')
  const n = socket.address().port
  await new Promise(resolve => socket.close(resolve))
  return n
}
async function until(fn) {
  for (let i=0; i<80; i++) {
    try { if (await fn()) return } catch {}
    await pause(50)
  }
  throw new Error('Local process was not ready')
}

let browser
try {
  const apiPort = await port()
  const uiPort = await port()
  const origin = 'http://127.0.0.1:' + uiPort
  const endpoint = 'https://127.0.0.1:' + apiPort
  admin('init', '--endpoint', endpoint, '--stun-port', '0')
  run(server, ['serve','--data',state,'--admin-port',String(uiPort)])
  await until(async () => (await fetch(origin)).ok)
  assert.equal((await fetch(origin+'/healthz')).status,404)
  const headers = { 'X-Awa-Admin': '1', 'Content-Type':'application/json', Origin:origin }
  const code = admin('admin-code')
  const post = {method:'POST', headers, body:JSON.stringify({code})}
  assert.equal((await fetch(origin+'/api/state', {headers})).status,401)
  assert.equal((await fetch(origin+'/api/session', {...post, headers:{...headers,Origin:'https://example.invalid'}})).status,403)
  assert.equal((await fetch(origin+'/api/session', {...post, headers:{...headers,'X-Awa-Admin':''}})).status,403)
  browser = await ({chromium,firefox,webkit})[process.env.AWA_TEST_BROWSER || 'chromium'].launch()
  const page = await browser.newPage({ viewport: {width: 1280, height: 820}, reducedMotion:'reduce' })
  const errors = []
  page.on('pageerror',e=>errors.push(e.message))
  page.setDefaultTimeout(6000)
  const click = name => page.getByRole('button',{ name, exact:true }).first().click()
  const field = name => page.getByLabel(name, {exact:true}).first()
  const go = name => page.locator('nav button').filter({hasText:name}).click()
  const publicUI = await page.request.get(endpoint+'/', {ignoreHTTPSErrors:true})
  assert.equal(publicUI.status(),404)
  assert.equal((await page.request.get(endpoint+'/api/state',{ignoreHTTPSErrors:true})).status(),404)
  await page.goto(origin)
  await field('一次性登录码').fill(code)
  await click('进入控制台')
  await page.getByRole('heading',{name:'网络概览'}).waitFor()
  assert.equal((await fetch(origin+'/api/session',post)).status,401)
  await guide(page,'admin-advanced',['邀请设备',page.locator('nav button').filter({hasText:'中继服务'}),page.locator('nav button').filter({hasText:'实例设置'})])
  await click('邀请设备')
  await click('生成邀请')
  await page.getByRole('button',{name:'下载邀请文件'}).waitFor()
  assert.equal(await page.locator('.qr svg').count(),0)
  await guide(page,'admin-invite',['显示二维码','下载邀请文件'])
  await click('显示二维码')
  await page.locator('.qr svg').waitFor()
  await click('收起二维码')
  assert.equal(await page.locator('.qr svg').count(),0)
  const ticket = join(folder,'office.invite')
  const downloading = page.waitForEvent('download')
  await click('下载邀请文件')
  await (await downloading).saveAs(ticket)
  await click('关闭')
  const fingerprint = JSON.parse(admin('info')).fingerprint
  const id = peer('init','--name','办公室').id
  run(agent,['--data',local,'run'])
  await until(() => { execFileSync(agent,['--data',local,'status'],{stdio:'ignore'}); return true })
  assert.equal(peer('inspect','--file',ticket).instance, fingerprint)
  assert.equal(peer('join','--file',ticket,'--fingerprint',fingerprint).phase,'pending')
  await go('设备管理')
  await click('刷新数据')
  const row = page.locator('.device-row').filter({hasText:'办公室'})
  await row.click()
  await click('批准')
  await page.getByText(id, {exact: true}).waitFor()
  await guide(page,'admin-approve',[page.getByRole('checkbox').locator('..'),'确认批准'])
  await page.getByRole('checkbox').check()
  await click('确认批准')
  await until(() => JSON.parse(admin('devices'))[0].state === 'approved')
  await row.click()
  await click('分组与备注')
  await field('分组').fill('本地测试')
  await field('备注').fill('临时设备')
  await click('保存')
  await row.getByText('临时设备').waitFor()
  await go('中继服务')
  if (JSON.parse(admin('info')).config.quicPort) {
    assert.equal(JSON.parse(admin('info')).config.quicPort,7444)
    await page.locator('.quic-setting').getByText('UDP 7444').last().waitFor()
    await click('设置端口')
    const enabled=field('开启 QUIC 中继')
    assert(await enabled.isChecked())
    await guide(page,'admin-quic',[enabled.locator('..'),page.getByRole('spinbutton'),'保存并应用'])
    await enabled.uncheck()
    await click('保存并应用')
    await until(() => !JSON.parse(admin('info')).config.quicPort)
    await page.locator('.quic-setting').getByText('已关闭').last().waitFor()
    await click('设置端口')
    await enabled.check()
    const custom = await port()
    await page.getByRole('spinbutton').fill(String(custom))
    await click('保存并应用')
    await until(() => JSON.parse(admin('info')).config.quicPort===custom)
    await page.locator('.quic-setting').getByText('UDP '+custom).last().waitFor()
  }
  await click('编辑限制')
  await field('最大并发会话数').fill('7')
  await guide(page,'admin-quotas',[field('最大并发会话数'),'保存并应用'])
  await click('保存并应用')
  await until(() => JSON.parse(admin('info')).config.maxRelays === 7)
  await page.setViewportSize({width:390,height:844})
  for (const name of ['概览','设备','拓扑','中继','日志','设置']) {
    await go(name)
    await page.waitForTimeout(90)
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  }
  await go('设备')
  await row.click()
  await click('吊销设备')
  await page.getByRole('checkbox').check()
  await click('确认吊销')
  await until(() => JSON.parse(admin('devices'))[0].state === 'revoked')
  await click('退出登录')
  await field('一次性登录码').waitFor()
  assert.deepEqual(errors,[])
  console.log('OK: embedded console, API isolation, login, invite, enrollment, approval, labels, quotas, mobile, revocation, logout')
} finally {
  await browser?.close()
  for (const child of children.reverse()) {
    if (child.exitCode == null && child.signalCode == null) {
      const stopped = once(child, 'exit')
      child.kill()
      await stopped
    }
  }
  rmSync(folder, { recursive:true, force:true })
}
