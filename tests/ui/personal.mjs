// End-to-end personal onboarding. All devices and their keys are disposable.
import { strict as assert } from 'node:assert'
import { execFileSync, spawn } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { mkdtempSync, rmSync, mkdirSync, readFileSync } from 'node:fs'
import { once } from 'node:events'
import { createServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as pause } from 'node:timers/promises'
import { chromium } from 'playwright'
import { guide } from './guide.mjs'

const root = resolve(import.meta.dirname, '../..')
const exe = process.env.AWA_SERVER_EXE || join(root,'artifacts/linux-x64/server/awaconnect-server')
const agent = process.env.AWA_AGENT || join(root,'artifacts/linux-x64/agent/awaconnect')
const dir = mkdtempSync(join(tmpdir(),'awa-personal-'))
const children=[]
const preview=process.env.AWA_PREVIEW
const owner=randomBytes(18).toString('hex')
const password=randomBytes(18).toString('hex')
const web=process.env.AWA_WEB_ROOT
let browser
async function port() {
  const sock=createServer().listen(0,'127.0.0.1')
  await once(sock,'listening')
  const number=sock.address().port
  await new Promise(resolve=>sock.close(resolve))
  return number
}
async function until(fn) {
  for(let i=0;i<80;i++){
    try{ if(await fn())return }catch{}
    await pause(100)
  }
  throw Error('Condition not met')
}
function run(executable, args) {
  const p=spawn(executable,args,{stdio:['ignore','ignore','inherit']})
  children.push(p)
  return p
}

async function localConsole(portNumber, call, height=870) {
  const tab=await browser.newPage({locale:'zh-CN',viewport:{width:1210,height}})
  tab.setDefaultTimeout(15000)
  // The accessibility mirror positions the AwAUI controls in canvas coordinates.
  await tab.goto('http://127.0.0.1:'+portNumber+'/')
  await tab.locator('#boot').waitFor({state:'detached',timeout:22000})
  const press=async(label,role='button')=>{
    const el=tab.locator('[data-awaui-a11y]').getByRole(role,{name:label,exact:typeof label==='string'}).first()
    await el.waitFor({state:'attached'})
    await pause(330)
    const center = () => el.evaluate(e=>[
      parseFloat(e.style.left)+parseFloat(e.style.width)/2, parseFloat(e.style.top)+parseFloat(e.style.height)/2
    ])
    for(let n=0; n<8; n++) {
      const [x,y]=await center()
      assert(x>=0&&y>=0&&x<1210&&y<height,'Outside viewport '+label)
      await tab.mouse.move(x,y)
      await pause(130)
      const [left,top]=await center()
      if(x!==left || y!==top) continue
      await tab.mouse.click(x,y,{delay:40})
      await pause(265)
      return
    }
    assert.fail('Control kept moving: '+label)
  }
  const enter=async(label,value)=>{
    await press(label,'textbox')
    await tab.keyboard.press('Control+a')
    if(value.length>180)await tab.keyboard.insertText(value)
    else await tab.keyboard.type(value,{delay:12})
    await pause(170)
  }
  await enter('一次性登录码',call('web-code').code)
  await press('安全登录')
  const image=async label=>{
    await tab.bringToFront()
    await press(label)
    await tab.getByRole('button',{name:'放大二维码'}).first().waitFor({state:'attached'})
    await pause(550)
    const buffer=await tab.screenshot()
    await press('关闭')
    return buffer
  }
  const scan=async(buffer,button)=>{
    await tab.bringToFront()
    await press('识别二维码')
    const [picker]=await Promise.all([tab.waitForEvent('filechooser'),press('从图片识别二维码')])
    await picker.setFiles({name:'code.png',mimeType:'image/png',buffer})
    await tab.getByRole('button',{name:button,exact:true}).first().waitFor({state:'attached'})
    await pause(390)
  }
  return {tab,press,enter,image,scan}
}
async function onboard(portNumber,call,setupImage) {
  const device=await localConsole(portNumber,call)
  const {tab,press,enter}=device
  await press('个人登录')
  await tab.getByRole('button',{name:'识别二维码图片'}).waitFor({state:'attached'})
  await pause(450)
  const [picker]=await Promise.all([tab.waitForEvent('filechooser'),press('识别二维码图片')])
  await picker.setFiles({name:'center.png',mimeType:'image/png',buffer:setupImage})
  await tab.getByRole('button',{name:'重新输入中心地址',exact:true}).waitFor({state:'attached'})
  await pause(350)
  assert(!call('status').center)
  await enter('设备密码',password)
  await press('登录')
  await until(()=>call('status').account?.pending)
  assert.equal(await tab.evaluate(secret=>document.body.innerHTML.includes(secret)||[...document.querySelectorAll("textarea,input")].some(e=>e.value?.includes(secret)),password),false)
  return {...device,code:call('status').account.code}
}

async function quickShare(home,notebook) {
  const first=home.device,second=notebook.device
  await until(()=>home.call('status').devices.some(p=>p.id===notebook.id&&p.trusted&&p.online))
  await first.tab.bringToFront()
  await first.tab.getByRole('button',{name:'随身笔记本',exact:true}).first().waitFor({state:'attached'})
  await pause(400)
  for(const label of ['实时流量','最近 60 秒','下载','上传'])
    await first.tab.getByText(label,{exact:true}).waitFor({state:'attached'})
  await guide(first.tab,'personal-home',['共享此设备','随身笔记本',['实时流量','caption']])
  await guide(first.tab,'home-hero')
  await first.press('共享此设备')
  await first.press('应用共享')
  await first.press('远程桌面')
  await pause(350)
  await first.press(/^允许 随身笔记本/,'switch')
  await first.tab.getByRole('switch',{name:/^允许 随身笔记本/,checked:true}).waitFor({state:'attached'})
  await first.press('7 天')
  await first.tab.getByText(/^远程桌面 · TCP/).first().waitFor({state:'attached'})
  await guide(first.tab,'personal-share',['远程桌面',[/^允许 随身笔记本/,'switch'],'7 天','开始共享'])
  await first.press('开始共享')
  await until(()=>home.call('status').services.length===2)
  await first.press('共享详情')
  await first.press('查看共享码')
  const shareImage=await first.image('显示共享二维码')
  await second.tab.bringToFront()
  await second.tab.getByRole('dialog',{name:'可用服务'}).waitFor({state:'attached'})
  assert.equal(notebook.call('status').accesses.length,0,'prompt created a listener')
  await guide(second.tab,'shared-device',['一键连接'])
  await second.press('关闭')
  await second.scan(shareImage,'建立映射')
  assert.equal(notebook.call('status').accesses.length,0,'preview created a listener')
  await second.press('取消')
  await second.tab.bringToFront()
  await second.press('查看共享')
  await second.press('一键连接')
  await until(()=>notebook.call('status').accesses.length===2)
  const rules=home.call('status').services
  assert.deepEqual(rules.map(s=>s.protocol).sort(),['tcp','udp'])
  assert(rules.every(s=>s.allow.length===1&&s.allow[0]===notebook.id))
  home.call('remove','--id',rules[0].id)
  await first.tab.close()
  await second.tab.close()
  console.log('OK AwAUI device login, personal share and one-click TCP + UDP setup')
}

try {
  const ui=await port(), api=await port()
  const origin='http://127.0.0.1:'+ui
  run(exe,['--data',join(dir,'center'),'--admin-port',String(ui)])
  await until(async()=>(await fetch(origin)).ok)
  browser=await chromium.launch(web ? {args:['--use-gl=angle','--use-angle=swiftshader','--enable-unsafe-swiftshader']} : {})
  const page=await browser.newPage({viewport:{width:1360,height:900},reducedMotion:'reduce'})
  const errors=[]
  page.on('pageerror',e=>errors.push(e.message))
  page.setDefaultTimeout(9000)
  const fill=(name,value)=>page.getByLabel(name,{exact:true}).first().fill(value)
  const click=name=>page.getByRole('button',{name,exact:true}).first().click()
  async function view(name) {
    if(preview)mkdirSync(preview,{recursive:true})
    for(const width of [390,1360]){
      await page.setViewportSize({width,height:width===390?844:900})
      await page.evaluate(()=>window.scrollTo(0,0))
      assert(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth),'overflow '+name)
      if(preview)await page.screenshot({path:join(preview,name+(width===390?'-mobile':'')+'.png'),fullPage:true})
    }
  }
  await page.goto(origin)
  await fill('站点标题','星河家庭网络')
  await fill('设备连接地址','https://127.0.0.1:'+api)
  await click('下一步')
  await fill('管理员账号','owner')
  await fill('登录密码',owner)
  await fill('确认密码',owner)
  await click('完成初始化')
  await page.getByRole('heading',{name:'登录管理中心'}).waitFor({timeout:25000})
  await fill('管理员账号','owner')
  await fill('登录密码',owner)
  await click('进入控制台')
  await page.getByRole('heading',{name:'我的设备'}).waitFor()
  await view('personal-empty')
  await guide(page,'center-empty',['设置设备账号','高级模式'],true)
  await click('设置设备账号')
  await fill('设备账号','home')
  await fill('设备密码',password)
  await fill('再次输入设备密码',password)
  await click('保存并添加设备')
  assert.equal(await page.locator('.qr svg').count(),0)
  await guide(page,'center-add',['显示二维码','复制中心名片',page.getByText('使用命令行添加设备')])
  await click('显示二维码')
  await page.locator('.qr svg').waitFor()
  const [download]=await Promise.all([page.waitForEvent('download'),click('保存二维码图片')])
  assert.equal(download.suggestedFilename(),'AwaConnect-login.png')
  const setupImage=readFileSync(await download.path())
  assert.equal(setupImage.readUInt32BE(),0x89504e47)
  await page.getByText('使用命令行添加设备').click()
  await page.getByText('awaconnect auth AwaConnect-login.png',{exact:true}).waitFor()
  await click('返回我的设备')
  const card=await (await fetch(origin+'/api/connect',{headers:{'X-Awa-Admin':'1'}})).json()
  const address='awacenter1.'+Buffer.from(JSON.stringify(card)).toString('base64url')
  const nodes=[]
  const other=join(dir,'another-approval.png')
  for(const name of ['家中电脑','随身笔记本','我的手机']){
    const args=['--data',join(dir,'client'+nodes.length)]
    const call=(...cmd)=>JSON.parse(execFileSync(agent,[...args,...cmd],{input:cmd[0]==='login'?password+'\n':'',stdio:['pipe','pipe','pipe']})).data
    const id=call('init','--name',name).id
    const localPort=web&&nodes.length<2?await port():null
    run(agent,[...args,'run',...(localPort?['--web',String(localPort),'--web-root',web]:[])])
    await until(()=>call('status').id===id)
    const loginImage=localPort&&nodes.length?await nodes[0].device.image('添加设备二维码'):setupImage
    const device=localPort?await onboard(localPort,call,loginImage):null
    const {code}=device??call('login','--account','home','--center',address,'--password-stdin')
    if(device && nodes.length===1) {
      const manager=nodes[0]
      await guide(device.tab,'center-confirm-code',['显示确认二维码','核对完整指纹'])
      const image=await device.image('显示确认二维码')
      await until(()=>manager.call('status').account.requests.some(r=>r.id===id))
      await pause(1350)
      await manager.device.scan(image,'确认加入')
      await guide(manager.device.tab,'manager-review',[['新设备上的确认码','textbox'],'确认加入'])
      assert(call('status').account.pending)
      await manager.device.press('确认加入')
      console.log('OK two login QR sources and device-bound confirmation on a manager')
    } else {
      await click('刷新数据')
      await click('确认设备')
      if(!nodes.length) {
        call('qr','approval','--png',other,'--json')
        await page.getByText('允许这台设备确认以后的加入申请').click()
        await guide(page,'center-approve',[page.getByLabel('新设备上的 8 位确认码'),'从图片识别确认二维码',page.getByText('允许这台设备确认以后的加入申请'),'确认加入'])
      }
      if(nodes.length===2){
        const input=page.locator('input[type=file]')
        const path=join(dir,'approval.png')
        call('qr','approval','--png',path,'--json')
        await input.setInputFiles({name:'invalid.png',mimeType:'image/png',buffer:setupImage})
        await page.getByText(/请选择新设备的确认二维码/).waitFor()
        await input.setInputFiles(other)
        await page.getByText(/二维码不属于本中心/).waitFor()
        await input.setInputFiles(path)
        const digits=page.getByLabel('新设备上的 8 位确认码')
        await until(async()=>await digits.inputValue()===code)
        assert.equal(call('status').account.pending,true)
      } else await fill('新设备上的 8 位确认码',code)
      await click('确认加入')
    }
    await until(()=>call('status').phase==='online')
    nodes.push({call,id,device,localPort})
    if(web&&nodes.length===2)await quickShare(...nodes)
  }
  const [home,notebook,phone]=nodes
  await until(()=>home.call('status').devices.filter(p=>p.trusted).length===2)
  const group=home.call('preset','--name','Moonlight 串流','--preset','moonlight','--host','127.0.0.1','--allow',notebook.id+','+phone.id)
  home.call('offline','--id',group.id,'--peer',notebook.id,'--days','7')
  home.call('preset','--name','远程桌面','--preset','rdp','--host','127.0.0.1','--allow',notebook.id)
  await page.getByText('Moonlight 串流',{exact:true}).waitFor()
  await page.getByText(/可离线至/).first().waitFor()
  await page.locator('.toast').waitFor({state:'hidden'})
  await page.locator('.p-card').filter({hasText:'我的手机'}).click()
  await guide(page,'manager-change',['设为管理设备'])
  await click('设为管理设备')
  await click('确认变更')
  await until(()=>phone.call('status').account?.manager && !home.call('status').account?.manager)
  await page.locator('.toast').waitFor({state:'hidden'})
  await view('personal')
  await guide(page,'center-devices',['添加设备','高级模式','停止共享'],true)
  await guide(page,'center-hero',[],true)
  if(web && process.env.AWA_GUIDE_DIR) {
    const {tab,press}=await localConsole(home.localPort,home.call,1120)
    await press('共享此设备')
    await press('虚拟组网')
    await press(/^允许 随身笔记本/,'switch')
    await press(/^允许 我的手机/,'switch')
    const members=tab.getByRole('switch',{name:/^允许成员互访/})
    await members.waitFor({state:'attached'})
    assert.equal(await members.getAttribute('aria-checked'),'false')
    await guide(tab,'family-isolation',[[/^允许 随身笔记本/,'switch'],[/^允许 我的手机/,'switch'],[members,'switch']])
    await press(/^允许成员互访/,'switch')
    await press('高级选项')
    const direct=tab.getByRole('switch',{name:/^优先直连/})
    await direct.waitFor({state:'attached'})
    assert.equal(await direct.getAttribute('aria-checked'),'false')
    await guide(tab,'family-forward',[[members,'switch'],[direct,'switch'],'保存并检查网卡'])
    await tab.close()
  }
  await click('切换主题')
  await view('personal-light')
  await click('停止共享')
  await click('发送停止请求')
  await until(()=>home.call('status').services.some(s=>!s.enabled))
  await page.locator('.p-card').filter({hasText:'我的手机'}).click()
  await click('撤销设备访问')
  await click('确认撤销')
  await until(()=>phone.call('status').phase==='revoked')
  await click('高级模式')
  await page.getByRole('heading',{name:'网络概览'}).waitFor()
  let inviteImage
  if(web){
    await click('邀请设备')
    await click('生成邀请')
    await click('显示二维码')
    inviteImage=await page.locator('.qr svg').screenshot()
    await click('关闭')
  }
  await click('个人模式')
  await page.getByRole('heading',{name:'我的设备'}).waitFor()
  // Migrate an existing manual enrollment through the personal dashboard.
  const cli=(op,...args)=>execFileSync(exe,[op,'--data',join(dir,'center'),...args],{stdio:['ignore','pipe','pipe']})
  const ticket=join(dir,'manual.awainvite'), profile=['--data',join(dir,'manual')]
  const existing=(...args)=>JSON.parse(execFileSync(agent,[...profile,...args],{stdio:['ignore','pipe','pipe']})).data
  const legacy=existing('init','--name','原有电脑')
  const legacyPort=web?await port():null
  run(agent,[...profile,'run',...(web?['--web',String(legacyPort),'--web-root',web]:[])])
  await until(()=>existing('status').id===legacy.id)
  const old=legacyPort?await localConsole(legacyPort,existing):null
  if(old) {
    await old.scan(inviteImage,'提交登记')
    assert.equal(existing('status').phase,'unpaired')
    const check=old.tab.getByRole('switch',{name:'我已在中心主机核对完整指纹'})
    assert.equal(await check.getAttribute('aria-checked'),'false')
    await old.press('我已在中心主机核对完整指纹','switch')
    await old.press('提交登记')
    await until(()=>existing('status').phase==='pending')
  } else {
    cli('invite','--out',ticket)
    existing('join','--file',ticket,'--fingerprint',card.instance)
  }
  cli('approve','--id',legacy.id)
  existing('reconnect')
  await until(()=>existing('status').phase==='online')
  await click('刷新数据')
  await page.getByRole('button',{name:/迁入已登记的设备/}).click()
  await click('选择设备')
  await page.getByRole('checkbox').check()
  await click('生成迁入码')
  const digits=await page.locator('.p-digits').innerText()
  assert.match(digits,/^\d{4} \d{4}$/)
  assert.equal(await page.locator('.qr svg').count(),0)
  await click('显示二维码')
  await page.locator('.qr svg').waitFor()
  const transferImage=await page.locator('.qr svg').screenshot()
  await click('收起二维码')
  if(old) {
    await old.scan(transferImage,'确认迁入')
    assert(!existing('status').account)
    await old.press('确认迁入')
    await until(()=>existing('status').account?.members.includes(home.id))
    await old.tab.close()
  } else {
    execFileSync(agent,[...profile,'transfer','--code-stdin'],{input:digits+'\n',stdio:['pipe','pipe','pipe']})
  }
  await page.getByText(/已迁入个人网络。原有共享/).waitFor()
  await until(()=>existing('status').account.members.includes(home.id))
  await page.keyboard.press('Escape')
  await page.locator('.p-card').filter({hasText:'原有电脑'}).waitFor()
  assert.equal(await page.evaluate(()=>localStorage.length+sessionStorage.length),0)
  assert.deepEqual(errors,[])
  console.log('OK personal dashboard, 3 approvals, existing device transfer, share, offline receipt, stop, revoke, advanced mode, mobile')
} finally {
  await browser?.close()
  for(const child of children.reverse())if(child.exitCode===null)child.kill()
  await Promise.all(children.map(c=>c.exitCode===null&&c.signalCode===null?once(c,'exit'):null))
  rmSync(dir,{recursive:true,force:true})
}
