// Run only through tests/docker/verify.sh with the --ui option. Never approve
// a device or recreate a container in the operator's own Compose project.
import { strict as assert } from 'node:assert'
import { execFileSync, spawn } from 'node:child_process'
import { chromium } from 'playwright'
import { readFileSync, mkdtempSync, rmSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { setTimeout as pause } from 'node:timers/promises'
import { once } from 'node:events'
import { tmpdir } from 'node:os'
import { guide } from './guide.mjs'

assert.match(process.env.COMPOSE_PROJECT_NAME ?? '', /^awa-compose-test-[a-f0-9]{16}$/)
const endpoint=execFileSync('docker',['compose','port','center',process.argv[2]],{encoding:'utf8'}).trim()
assert.equal(endpoint,'127.0.0.1:'+process.argv[2])
const dir = mkdtempSync(join(tmpdir(),'awa-docker-qa-'))
const agent = process.env.AWA_AGENT ?? resolve(import.meta.dirname,'../../artifacts/linux-x64/agent/awaconnect')
const name = 'QA Laptop'
const url = 'http://'+endpoint
const secret = key=>readFileSync(join('.secrets',key),'utf8').trim()
const args=['--data',join(dir,'identity')]
const client=(...cmd)=>JSON.parse(execFileSync(agent,[...args,...cmd],{input:cmd[0]==='login'?secret('personal')+'\n':'',stdio:['pipe','pipe','pipe']})).data
const browser=await chromium.launch()
let background
async function waitFor(check) {
  for(let i=0;i<100;i++){
    try { if(check()) return } catch {}
    await pause(180)
  }
  throw Error('Expected client state was not reached')
}
try {
  const page=await browser.newPage({viewport:{width:1240,height:786},reducedMotion:'reduce'})
  page.setDefaultTimeout(8000)
  const click=name=>page.getByRole('button',{name,exact:true}).first().click()
  const fill=(name,value)=>page.getByLabel(name,{exact:true}).first().fill(value)
  const login=async()=>{
    await page.goto(url)
    await page.getByRole('heading',{name:'登录管理中心'}).waitFor()
    await fill('管理员账号','admin')
    if(!background) await guide(page,'docker-login',[['管理员账号','label'],['登录密码','label'],'进入控制台'])
    await fill('登录密码',secret('admin'))
    await click('进入控制台')
    await page.getByRole('heading',{name:'我的设备'}).waitFor()
  }
  await login()
  await guide(page,'docker-devices',['添加设备','查看连接方式','高级模式'],true)
  const card=async()=>await (await fetch(url+'/api/connect',{headers:{'X-Awa-Admin':'1'}})).json()
  const origin=await card()
  const address='awacenter1.'+Buffer.from(JSON.stringify(origin)).toString('base64url')
  const id=client('init','--name',name).id
  background=spawn(agent,[...args,'run'],{stdio:'ignore'})
  await waitFor(()=>client('status').id===id)
  const {code}=client('login','--account','devices','--center',address,'--password-stdin')
  await click('刷新数据')
  await click('确认设备')
  await fill('新设备上的 8 位确认码',code)
  await click('确认加入')
  await waitFor(()=>client('status').phase==='online')
  console.log('OK administrator, device password, explicit review and online client')
  execFileSync('docker',['compose','up','--force-recreate','--no-build','-d','--wait','--wait-timeout','90'],{stdio:'inherit'})
  assert.deepEqual(await card(),origin)
  await waitFor(()=>client('status').phase==='online')
  await page.context().clearCookies()
  await page.evaluate(()=>{localStorage.clear();sessionStorage.clear()})
  await login()
  await page.getByText(name,{exact:true}).first().waitFor()
  console.log('OK unchanged center identity, administrator and approved device after recreation')
} finally {
  if (background && background.exitCode===null) {
    const done=once(background,'exit')
    background.kill()
    await done
  }
  await browser.close()
  rmSync(dir,{recursive:true,force:true})
}
