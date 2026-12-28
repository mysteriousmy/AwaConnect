import { guide } from './guide.mjs'
// Disposable first-run workflow. Optional SQL fixtures must be newly-created,
// empty databases on loopback. Credentials never enter a command line or log.
import { strict as assert } from 'node:assert'
import { execFileSync, spawn } from 'node:child_process'
import { once } from 'node:events'
import { randomBytes } from 'node:crypto'
import { existsSync, mkdtempSync, mkdirSync, readFileSync, rmSync, statSync } from 'node:fs'
import { createServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as pause } from 'node:timers/promises'
import { chromium, firefox, webkit } from 'playwright'

const root = resolve(import.meta.dirname, '../..')
const exe = resolve(process.env.AWA_SERVER_EXE || join(root, 'artifacts/linux-x64/server/awaconnect-server'))
const driver = process.env.AWA_TEST_DRIVER || 'SQLite'
const folder = mkdtempSync(join(tmpdir(), 'awa-setup-'))
const defaults = process.env.AWA_TEST_DEFAULT_START === '1'
const state = join(folder, defaults ? 'data' : 'center')
const cmd = op => execFileSync(exe, defaults ? [op] : [op,'--data',state], {cwd:folder,encoding:'utf8'}).trim()
const user = 'owner'
const pass = randomBytes(20).toString('hex')
const title = '星河家庭网络'
const preview = process.env.AWA_SETUP_PREVIEW
if (preview) mkdirSync(preview, {recursive:true})
async function freePort() {
  const server = createServer().listen(0,'127.0.0.1')
  await once(server,'listening')
  const port = server.address().port
  await new Promise(resolve=>server.close(resolve))
  return port
}
let browser, child
const port = defaults ? 7450 : await freePort()
const endpoint = 'https://127.0.0.1:' + await freePort()
const origin = 'http://127.0.0.1:' + port
const headers = {'X-Awa-Admin':'1', 'Content-Type':'application/json', Origin:origin}
async function start() {
  child = spawn(exe,defaults ? [] : ['--data',state,'--admin-port',String(port)],{cwd:folder,stdio:['ignore','ignore','inherit']})
  for (let i=0; i<120; i++) {
    if (child.exitCode != null) throw Error('Server stopped during setup')
    try { if ((await fetch(origin+'/api/site',{headers})).ok) return } catch {}
    await pause(80)
  }
  throw Error('Server not ready')
}
async function stop() {
  if (child && child.exitCode == null && child.signalCode == null) {
    const done = once(child,'exit')
    child.kill()
    await done
  }
}
try {
  await start()
  assert.equal(existsSync(join(state,'setup.auth')),false)
  const test = {method:'POST',headers,body:JSON.stringify({storage:{driver:'sqlite'}})}
  assert.equal((await fetch(origin+'/api/setup/test',{...test,headers:{...headers,Origin:'https://example.invalid'}})).status,403)
  assert.equal((await fetch(origin+'/api/setup/test',test)).status,204)
  assert.equal((await fetch(origin+'/api/state',{headers})).status,401)
  browser = await ({chromium,firefox,webkit})[process.env.AWA_TEST_BROWSER || 'chromium'].launch()
  const page = await browser.newPage({viewport:{width:1360,height:900},reducedMotion:'reduce'})
  const errors = []
  page.on('pageerror',e=>errors.push(e.message))
  page.setDefaultTimeout(10000)
  const field = name=>page.getByLabel(name,{exact:true})
  const click = name=>page.getByRole('button',{name,exact:true}).first().click()
  async function view(name) {
    for (const width of [390,1360]) {
      await page.setViewportSize({width,height:width===390 ? 844 : 900})
      await page.evaluate(()=>window.scrollTo(0,0))
      if (preview) await page.waitForTimeout(240)
      assert(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth), 'overflow in '+name)
      if (preview) await page.screenshot({path:join(preview,name+(width===390?'-mobile':'')+'.png'),fullPage:true})
    }
  }
  await page.goto(origin)
  await field('站点标题').fill(title)
  await view('setup')
  await guide(page,'center-setup',[field('站点标题'),field('设备连接地址'),field('自定义监听地址、中继与数据库').locator('..'),'下一步'])
  assert.equal(await page.locator('input[autocomplete="one-time-code"]').count(),0)
  await field('设备连接地址').fill(endpoint)
  await field('自定义监听地址、中继与数据库').check()
  const quic = field('开启 QUIC 中继')
  const hasQuic = await quic.count() > 0
  if (hasQuic) {
    assert(await quic.isChecked())
    assert.equal(await field('QUIC 中继端口（UDP）').inputValue(),'7444')
    await quic.uncheck()
    assert.equal(await field('QUIC 中继端口（UDP）').count(),0)
    await quic.check()
  }
  await field('UDP 探测端口').fill('0')
  await click('下一步')
  await page.getByRole('heading',{name:'选择数据源'}).waitFor()
  await view('database')
  await guide(page,'center-storage',['SQLite','PostgreSQL','下一步'])
  await click('PostgreSQL')
  await view('postgres')
  await click(driver)
  if (driver!=='SQLite') {
    const name = process.env.AWA_TEST_DB
    assert.match(name,/^awa[a-z0-9]{10}$/)
    await field('端口').fill(process.env.AWA_TEST_DB_PORT)
    await field('数据库名').fill(name)
    await field('数据库用户').fill('awa')
    await field('数据库密码').fill(process.env.AWA_TEST_DB_PASSWORD)
    await field('校验 TLS 证书与主机名').uncheck()
    await click('测试连接并继续')
  } else await click('下一步')
  await field('管理员账号').fill(user)
  await view('owner')
  await guide(page,'center-owner',[field('管理员账号'),field('登录密码'),'完成初始化'])
  await field('登录密码').fill(pass)
  await field('确认密码').fill(pass)
  await click('完成初始化')
  await page.getByRole('heading',{name:'登录管理中心'}).waitFor({timeout:25000})
  await view('password')
  const login = async (name,password) => {
    await field('管理员账号').fill(name)
    await field('登录密码').fill(password)
    await click('进入控制台')
    await page.getByRole('heading',{name:'我的设备'}).waitFor()
    await click('高级模式')
    await page.getByRole('heading',{name:'网络概览'}).waitFor()
  }
  await login(user, pass)
  await page.waitForFunction(title=>document.title.includes(title),title)
  assert.equal((await page.evaluate(()=>localStorage.length+sessionStorage.length)),0)
  assert.equal((await page.context().cookies()).length,0)
  await page.locator('nav button').filter({hasText:'实例设置'}).click()
  await page.getByText(driver,{exact:true}).waitFor()
  await view('site')
  await click('编辑站点')
  await field('站点标题').fill('新站点')
  const newPass = randomBytes(20).toString('hex')
  await field('新密码').fill(newPass)
  await field('确认密码').fill(newPass)
  await field('当前密码').fill(pass)
  await click('保存并重新登录')
  await field('登录密码').waitFor()
  assert.equal(cmd('health'),'ok')
  const info = JSON.parse(cmd('info'))
  if (hasQuic) assert.equal(info.config.quicPort,7444)
  const config = readFileSync(join(state,'instance.json'),'utf8')
  const meta = cmd('audit') + config + JSON.stringify(info)
  assert(!meta.includes(pass) && !meta.includes(newPass))
  if (driver!=='SQLite') {
    assert(!meta.includes(process.env.AWA_TEST_DB_PASSWORD))
    assert.equal(statSync(join(state,'database.json')).mode & 0o777,0o600)
  }
  await stop()
  await start()
  const site = await (await fetch(origin+'/api/site',{headers})).json()
  assert.deepEqual(site,{title:'新站点',setup:false,passwordEnabled:true})
  assert.equal(JSON.parse(cmd('info')).fingerprint,info.fingerprint)
  assert.equal((await fetch(origin+'/api/setup/test',test)).status,401)
  for (const credentials of [{code:'0'.repeat(32)},{account:user,password:pass}]) {
    assert.equal((await fetch(origin+'/api/session',{headers,method:'POST',body:JSON.stringify(credentials)})).status,401)
  }
  await page.goto(origin+'/')
  await login(user,newPass)
  await click('退出登录')
  await click('使用本机一次性登录码')
  await field('一次性登录码').fill(cmd('admin-code'))
  await click('进入控制台')
  await page.getByRole('heading',{name:'网络概览'}).waitFor()
  assert.deepEqual(errors,[])
  console.log('OK',driver,'wizard, access control, desktop/mobile, password, settings, restart, local recovery')
} finally {
  await browser?.close()
  await stop()
  rmSync(folder,{recursive:true,force:true})
}
