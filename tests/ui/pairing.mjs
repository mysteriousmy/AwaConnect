import { guide } from './guide.mjs'
// Two fresh agents, no account, no central service and no non-loopback sockets.
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { createServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as wait } from 'node:timers/promises'
import { chromium } from 'playwright'

const root = resolve(import.meta.dirname, '../..')
const agent = process.env.AWA_AGENT || join(root,'artifacts/linux-x64/agent/awaconnect')
const web = process.env.AWA_WEB_ROOT || join(root,'artifacts/web/wwwroot')
const dir = mkdtempSync(join(tmpdir(),'awa-qr-'))
const children = []
const errors = []
const appearance = process.argv.includes('--appearance')
const mixed = process.argv.includes('--mixed')
const manual = process.argv.includes("--manual")
let browser

async function device(name) {
  const socket = createServer().listen(0, '127.0.0.1')
  await once(socket,'listening')
  const port = socket.address().port
  await new Promise(resolve => socket.close(resolve))
  const args = ['--data', join(dir,name)]
  const call = (...command) => JSON.parse(execFileSync(agent, [...args,...command], {
    timeout:8000, stdio:['ignore','pipe','ignore']
  })).data
  call('init','--name',name)
  if (mixed && name === '家中电脑') {
    // No UI, browser login, Web bundle or HTTP listener on this device.
    const proc = spawn(agent,[...args,'run','--advertise','127.0.0.1'], {stdio:['ignore','ignore','inherit']})
    children.push(proc)
    await eventually(()=>call('status').id)
    return {call, status:()=>call('status')}
  }
  const child = spawn(agent, [...args,'run','--web',String(port),'--web-root',web,'--advertise','127.0.0.1'],
    {stdio:['ignore','ignore','inherit']})
  children.push(child)
  const origin = 'http://127.0.0.1:'+port
  for (let i = 0; i < 100; i++) {
    if (child.exitCode != null) throw Error('agent exited')
    if (await fetch(origin).then(r=>r.ok,()=>false)) break
    await wait(90)
  }
  const tab = await browser.newPage({locale:'zh-CN',viewport:{width:1210,height:870}})
  await tab.context().grantPermissions(['clipboard-read','clipboard-write'],{origin})
  tab.on('pageerror', () => errors.push('page error'))
  tab.on('request', r => {
    if (!r.url().startsWith(origin+'/') && !r.url().startsWith('blob:')) errors.push('external request')
  })
  tab.setDefaultTimeout(10000)
  const control = (label,role='button') => tab.getByRole(role,{name:label,exact:true}).first()
  const ready = async (label,role) => control(label,role).waitFor({state:'attached'})
  async function press(label,role) {
    await ready(label,role)
    // AwAUI mirrors canvas controls into the DOM before the new modal has
    // finished measuring wrapped text. Recheck the target after moving.
    const center = () => control(label,role).evaluate(e => [
      parseFloat(e.style.left)+parseFloat(e.style.width)/2, parseFloat(e.style.top)+parseFloat(e.style.height)/2
    ])
    await wait(210)
    for(let n=0; n<8; n++) {
      const [x,y]=await center()
      assert(x>=0 && y>=0 && x<1210 && y<870,'Outside viewport '+label)
      await tab.mouse.move(x,y)
      await wait(100)
      const [left,top]=await center()
      if(x!==left || y!==top) continue
      await tab.mouse.click(x,y,{delay:36})
      await wait(230)
      return
    }
    assert.fail('Control kept moving: '+label)
  }
  async function picture(buffer) {
    if (buffer) {
      const [picker] = await Promise.all([tab.waitForEvent('filechooser'),press('从图片识别二维码')])
      await picker.setFiles({name:'pair.png',mimeType:'image/png',buffer})
    } else {
      await press('粘贴二维码截图')
    }
    await ready('核对配对信息','dialog')
    assert.equal(await tab.evaluate(()=>/awa(qr|pair)1\./.test(document.body.innerHTML)),false)
    assert.equal(call('status').devices.length,0)
    if (!manual) return
    if (buffer) await press('手动生成应答二维码或文件')
    assert.equal(await control('我已在对端设备上核对完整指纹','switch').getAttribute('aria-checked'),'false')
    // The dialog panel moves as the fingerprint block is laid out.
    await wait(500)
    await press('我已在对端设备上核对完整指纹','switch')
    await tab.getByRole('switch',{name:'我已在对端设备上核对完整指纹',checked:true}).waitFor({state:'attached'})
  }
  await tab.goto(origin)
  await tab.locator('#boot').waitFor({state:'detached',timeout:26000})
  await press('一次性登录码','textbox')
  await tab.keyboard.type(call('web-code').code,{delay:12})
  await press('安全登录')
  if(!appearance && (name==='家中电脑'||manual))await press('独立配对')
  return {tab,press,ready,picture,call,status:()=>call('status')}
}

async function theme(client) {
  const {tab,call,press,ready,status}=client
  const snap=async key=>{
    await wait(650)
    if(process.env.AWA_SCREENSHOTS)await tab.screenshot({path:join(process.env.AWA_SCREENSHOTS,key+'.png')})
  }
  await ready('独立配对')
  await snap('first')
  await guide(tab,'start',['个人登录','独立配对','识别二维码','设置'])
  await press('设置')
  await ready('海湾蓝')
  await snap('dark')
  await guide(tab,'appearance',[['深色模式','switch'],'海湾蓝',['减少动效','switch']])
  await press('海湾蓝')
  await wait(700)
  assert.equal(status().preferences.theme,'ocean')
  await press('深色模式','switch')
  await snap('light')
  await guide(tab,'daylight')
  assert.equal(status().preferences.dark,false)
  await press('减少动效','switch')
  await wait(450)
  assert.equal(status().preferences.reduced,true)
  await press('我的设备')
  await snap('light-home')
  call('preferences','--theme','iris','--auto-update','false')
  await wait(1200)
  await snap('iris')
  await tab.setViewportSize({width:390,height:844})
  await snap('phone')
  await press('设置')
  await tab.mouse.move(255,568)
  await tab.mouse.wheel(0,490)
  await snap('phone-settings')
  assert.deepEqual(errors,[])
  console.log('OK: shared CLI/UI preferences, theme, light and reduced motion')
}

async function eventually(condition) {
  for (let i=0; i<120; i++) {
    try { if(condition()) return } catch {}
    await wait(125)
  }
  assert.fail('Timed out waiting for peer state')
}

async function discovery(phone,home) {
  const {tab,press,ready,status}=phone
  const snap=async key=>{
    await tab.mouse.move(4,4)
    await wait(500)
    if(process.env.AWA_SCREENSHOTS)await tab.screenshot({path:join(process.env.AWA_SCREENSHOTS,key+'.png')})
  }
  const details=async()=>{
    await press('家中电脑')
    await press('网络诊断')
    await ready('网络诊断','dialog')
    await ready('独立寻址设置')
  }
  assert.equal(status().nat.ipv4.provider,'off')
  await details()
  await snap('path-before')
  await guide(tab,'ipv4-path',['更新连接地址',['独立寻址设置','button','se']])
  await press('独立寻址设置')
  await ready('独立寻址','dialog')
  await snap('options-before')
  await press('自动')
  await ready('保存探测设置')
  await snap('options-auto')
  await guide(tab,'ipv4-options',['自动',['保存探测设置','button','ne'],'生成辅助节点部署命令'])
  // A draft is not consent. Never call a third-party STUN service in tests.
  assert.equal(status().nat.ipv4.provider,'off')
  await press('生成辅助节点部署命令')
  await ready('复制部署命令')
  await press('服务器公网 IPv4','textbox')
  await tab.keyboard.type('203.0.113.5',{delay:18})
  await snap('helper-setup')
  await guide(tab,'ipv4-helper',[['服务器公网 IPv4','textbox'],[/^允许 家中电脑 .+ 寻址$/,'switch','ne'],'复制部署命令'])
  await press('复制部署命令')
  const cmd=await tab.evaluate(()=>navigator.clipboard.readText())
  assert.equal(cmd,'./awaconnect --data ./awa-helper helper --listen 0.0.0.0:7460 --endpoint 203.0.113.5:7460 --allow '+status().id+','+home.status().id+' --qr')
  await press('返回独立寻址')
  await press('自建')
  await press('自建 STUN','textbox')
  await tab.keyboard.type('192.0.2.7:3478',{delay:14})
  await snap('options-custom')
  await press('保存探测设置')
  await eventually(()=>status().nat.ipv4.state==='unreachable')
  await wait(1300)
  await details()
  await snap('path-unreachable')
  await press('更新连接地址')
  await press('生成地址二维码')
  await ready('放大二维码')
  await tab.getByText('未包含公网 IPv4。仍可尝试局域网或 IPv6 直连。',{exact:true}).first().waitFor({state:'attached'})
  await press('关闭')
  await details()
  await press('独立寻址设置')
  await ready('自建 STUN','textbox')
  await tab.setViewportSize({width:390,height:844})
  await snap('phone-custom')
  await press('自动')
  await snap('phone-auto')
  assert.equal(status().nat.ipv4.provider,'custom')
  await tab.setViewportSize({width:1210,height:870})
  await wait(450)
  // Discard the draft. A concurrent CLI change should stay in effect.
  phone.call('paths','--stun','off')
  await eventually(()=>status().nat.ipv4.provider==='off')
  await press('关闭')
  await details()
  await tab.setViewportSize({width:390,height:844})
  await snap('phone-path')
  assert.deepEqual(errors,[])
  console.log('OK: independent IPv4 controls, opt-in, deployment command, custom probe failure, mobile layout')
}

async function mixedPair(home) {
  const offer=join(dir,'invitation.png')
  home.call('pair','--png',offer,'--json')
  const phone=await device('手机')
  await phone.press('识别二维码')
  await phone.picture(readFileSync(offer))
  await phone.press('发送配对请求')
  await phone.ready('配对请求','dialog')
  await eventually(()=>home.status().pairExchange?.phase==='incoming')
  const hash=home.status().pairExchange.fingerprint
  const short=hash.slice(0,8).toUpperCase()
  assert.equal(hash,phone.status().pairExchange.fingerprint)
  await phone.tab.getByText(short.slice(0,4)+' '+short.slice(4),{exact:true}).first().waitFor({state:'attached'})
  home.call('accept',short,'--json')
  await eventually(()=>phone.status().phase==='paired')
  await phone.ready('连接')
  if (process.argv.includes('--discovery')) return discovery(phone,home)
  await guide(phone.tab,'paired',['连接'])
  await phone.press('连接')
  await phone.ready('可用服务','dialog')
  await phone.press('关闭')
  home.call('share','moonlight','--to','手机','--json')
  await phone.ready('可用服务','dialog')
  await phone.ready('一键连接')
  assert.equal(phone.status().accesses.length,0)
  await guide(phone.tab,'incoming',['一键连接'])
  await phone.press('一键连接')
  await phone.ready('本地访问','dialog')
  await phone.press('关闭')
  await guide(phone.tab,'stream', ['查看共享',['本机入口','caption']])
  const routes=phone.status().accesses
  assert.equal(routes.length,7)
  assert.ok(routes.every(item=>item.bound && !item.withdrawn))
  home.call('unshare','moonlight','--json')
  await eventually(()=>phone.status().accesses.every(item=>item.withdrawn && !item.bound))
  await phone.tab.getByText('本机入口',{exact:true}).waitFor({state:'detached'})
  assert.deepEqual(errors,[])
  console.log('OK: headless CLI to AwAUI QR, matching approval, prompt, 7 listeners and withdrawal')
}

try {
  browser = await chromium.launch({args:['--use-gl=angle','--use-angle=swiftshader','--enable-unsafe-swiftshader']})
  const home = await device('家中电脑')
  if (appearance) await theme(home)
  else if (mixed) await mixedPair(home)
  else {
  await guide(home.tab,'invitation',['生成邀请二维码','导入邀请或应答'])
  await home.press('生成邀请二维码')
  await home.ready('放大二维码')
  await home.press('配对文件')
  await home.ready('复制文件内容')
  const [file] = await Promise.all([home.tab.waitForEvent('download'),home.press('保存配对文件')])
  assert.equal(file.suggestedFilename(),'AwaConnect.awapair')
  assert(readFileSync(await file.path(),'utf8').startsWith('awapair1.'))
  await home.press('二维码')
  const [png] = await Promise.all([home.tab.waitForEvent('download'),home.press('保存二维码图片')])
  assert.equal(png.suggestedFilename(),'AwaConnect-邀请.png')
  assert.equal(readFileSync(await png.path()).readUInt32BE(),0x89504e47)
  await home.press('放大二维码')
  await wait(520)
  const offer = await home.tab.screenshot()
  await home.press('缩小二维码')
  const phone = await device('手机')
  await phone.press(manual?'导入邀请或应答':'识别二维码')
  await phone.picture(offer)
  if(!manual) {
    assert(!phone.status().pairExchange)
    assert.equal(home.status().pairExchange.phase,'listening')
    await guide(phone.tab,'pair-request',['发送配对请求','手动生成应答二维码或文件'])
    await phone.press('发送配对请求')
    await phone.ready('配对请求','dialog')
    await phone.tab.getByText(/对方已收到请求/).first().waitFor({state:'attached'})
    await home.tab.bringToFront()
    await home.ready('核对一致，确认配对')
    const a=home.status(),b=phone.status()
    assert.equal(a.devices.length+b.devices.length,0)
    assert.equal(a.pairExchange.phase,'incoming')
    assert.equal(b.pairExchange.phase,'waiting')
    assert.equal(a.pairExchange.fingerprint,b.pairExchange.fingerprint)
    const short=a.pairExchange.fingerprint.slice(0,8).toUpperCase()
    for(const device of [home,phone]) {
      await device.tab.getByText(short.slice(0,4)+' '+short.slice(4),{exact:true}).first().waitFor({state:'attached'})
    }
    await guide(home.tab,'pair-confirm',[[short.slice(0,4)+' '+short.slice(4),'caption'],'核对一致，确认配对'])
    await home.press('核对一致，确认配对')
  } else {
    await phone.press('生成应答二维码')
    await phone.ready('放大二维码')
    await phone.tab.bringToFront()
    // Wait for the asynchronous QR preview to resize the result panel.
    await wait(500)
    await phone.press('复制二维码图片')
    await phone.tab.getByText('二维码图片已复制',{exact:true}).first().waitFor({state:'attached'})
    const reply = await phone.tab.evaluate(async () => {
      const item = (await navigator.clipboard.read()).find(entry => entry.types.includes('image/png'))
      if(!item) throw Error('Missing PNG after copy confirmation')
      const blob = await item.getType('image/png')
      return Array.from(new Uint8Array(await blob.arrayBuffer()))
    })
    await phone.press('关闭')
    await home.tab.bringToFront()
    await home.press('导入应答')
    await home.tab.evaluate(bytes => navigator.clipboard.write([new ClipboardItem({
      'image/png': new Blob([new Uint8Array(bytes)],{type:'image/png'})
    })]),reply)
    await home.picture()
    await home.press('完成配对')
  }
  await home.ready('连接')
  for (const [a,b] of [[home,phone],[phone,home]]) {
    const status = a.status()
    assert.equal(status.phase,'paired')
    assert.equal(status.devices[0].id,b.status().id)
    assert.equal(status.services.length + status.accesses.length,0)
    assert(!status.devices[0].contact)
  }
  if (!manual) {
    // Hold only the read-only directory operation offline. Cancellation must
    // stop the retries. A new click then succeeds without another user action.
    let blocked=true, attempts=0
    await home.tab.route('**/v1/api',async route=>{
      if(route.request().postDataJSON()?.op==='discover' && (blocked||attempts<2)) {
        attempts++
        await route.fulfill({status:400,json:{ok:false,error:'direct_unreachable',data:null}})
      } else await route.continue()
    })
    await home.press('连接')
    await home.ready('正在连接','dialog')
    await home.tab.getByText(/正在打洞/).first().waitFor({state:'attached'})
    await guide(home.tab,'punching',['取消连接'])
    await home.press('取消连接')
    const stopped=attempts
    await wait(1300)
    assert.equal(attempts,stopped)
    assert.equal(home.status().devices[0].contact,null)
    blocked=false
    attempts=0
  }
  // Catalog access is enough to establish a transport, never a service.
  await home.press('连接')
  await home.ready('可用服务','dialog')
  await wait(350)
  await home.press('关闭')
  for(const d of [home,phone]) {
    await d.tab.bringToFront()
    await d.ready('查看共享')
    await d.tab.getByText('已连接 · QUIC 直连',{exact:true}).first().waitFor({state:'attached'})
    const status = d.status()
    assert.equal(status.devices[0].contact.quicOpen,true)
    assert.equal(status.sessions.length,0)
    assert.equal(status.services.length + status.accesses.length,0)
  }
  if (!manual) {
    await home.tab.bringToFront()
    // The incoming hint should open the list itself, without importing.
    const added=phone.call('publish','--name','测试共享','--protocol','tcp',
      '--target','127.0.0.1:65510','--allow',home.status().id)
    await home.ready('可用服务','dialog')
    await home.ready('一键连接')
    assert.equal(home.status().accesses.length,0)
    await home.press('一键连接')
    await home.ready('本地访问','dialog')
    await home.press('关闭')
    assert.ok(home.status().accesses[0].bound)
    await home.press('查看共享')
    await home.ready('查看连接')
    phone.call('remove','--id',added.id)
    await home.tab.getByRole('button',{name:'一键连接',exact:true}).waitFor({state:'detached'})
    await home.tab.getByText(/暂无可用服务/).first().waitFor({state:'attached'})
    await home.press('关闭')
    for(let i=0;i<60 && !home.status().accesses[0].withdrawn;i++)await wait(100)
    assert.equal(home.status().accesses[0].withdrawn,true)
    assert.equal(home.status().accesses[0].bound,null)
    await home.tab.getByText('本机入口',{exact:true}).waitFor({state:'detached'})
  }
  assert.deepEqual(errors,[])
  console.log('OK: QR screenshot, downloads,',manual?'manual clipboard reply':'approval, cancel/retry, live catalog add/remove', 'idle link on both peers, no automatic import')
  }
} finally {
  await browser?.close()
  for (const proc of children) if(proc.exitCode == null) proc.kill('SIGTERM')
  await Promise.all(children.map(proc=>proc.exitCode!=null || proc.signalCode!=null ? undefined : once(proc,'exit')))
  rmSync(dir,{recursive:true,force:true})
}
