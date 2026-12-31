// Run the packaged LuCI view against synthetic ubus data. For documentation
// set AWA_LUCI_CSS to the verified firmware's bootstrap/cascade.css.
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {execFileSync} from 'node:child_process'
import {chromium} from 'playwright'
import {guide,guideDir} from './guide.mjs'

const dir=new URL('../../scripts/deploy/openwrt/luci/',import.meta.url)
const source=readFileSync(new URL('www/luci-static/resources/view/awaconnect/overview.js',dir),'utf8')
const schema=JSON.parse(execFileSync('sh',[new URL('usr/libexec/rpcd/awaconnect',dir).pathname,'list']))
const acl=JSON.parse(readFileSync(new URL('usr/share/rpcd/acl.d/luci-app-awaconnect.json',dir)))
const {read,write}=acl['luci-app-awaconnect']
assert.deepEqual(read.ubus.awaconnect,['status'])
assert.deepEqual(Object.keys(schema).sort(),[...read.ubus.awaconnect,...write.ubus.awaconnect].sort())
const theme=process.env.AWA_LUCI_CSS
if(guideDir) assert.ok(theme, 'Supply the verified LuCI stylesheet for captures')
const browser=await chromium.launch()
async function run(zh) {
  const page=await browser.newPage({viewport:{width:1080,height:900},locale:zh?'zh-CN':'en-US'})
  await page.route('**/*',r=>r.abort())
  await page.setContent('<main style="margin:40px auto;width:min(980px,92vw)"><h2>LuCI · AwaConnect</h2></main><div id="modal_overlay" tabindex="-1"><div class="modal"></div></div>')
  await page.addStyleTag(theme?{path:theme}:{content:'#modal_overlay {display:none} .modal-overlay-active #modal_overlay{display:block;position:fixed;inset:0;overflow:auto;background:white}'})
  const errors=[]
  page.on('pageerror',e=>errors.push(e.message))
  await page.evaluate(async ({source,schema,zh})=>{
    document.documentElement.lang=zh?'zh-CN':'en'
    const peer='1a2b3c4d'.repeat(8), id='a'.repeat(32)
    const data={name:'Router',version:'0.2.3',phase:'online',services:[],network:'managed',
      devices:[{id:peer,name:'Tablet',state:'connected',carrier:'quic',trusted:true}],sent:0,received:0}
    const status={enabled:true,agent:{ok:true,data}}
    window.calls=[]
    const modal=document.querySelector('#modal_overlay')
    const ui={
      showModal(title,items){
        const header=document.createElement('h4')
        header.textContent=title
        modal.firstElementChild.replaceChildren(header,...items)
        document.body.classList.add('modal-overlay-active')
        modal.scrollTop=0;modal.focus()
      },
      hideModal(){document.body.classList.remove('modal-overlay-active');modal.blur()},
      addNotification(_,body){throw Error(body.textContent)}
    }
    const rpc={declare({method,params}) {
      if(Object.keys(schema[method]).sort().join()!==[...params].sort().join()) throw Error(method)
      return async(...args)=>{
        if(method==='status')return status
        const payload=Object.fromEntries(params.map((name,i)=>[name,args[i]]))
        window.calls.push({method,...payload})
        if(method==='lan_routes')return {ok:true,data:{routes:[
          {range:'172.24.10.0/24',dev:'br-lan'}, {range:'172.24.30.0/24',dev:'br-lan',via:'172.24.10.2'}
        ]}}
        if(method==='lan_share'){
          data.services=[{id,name:payload.name,allow:[peer],enabled:true,net:{kind:'classic',mesh:true,revision:1,client:'10.90.3.2',
            mtu:1420,subnet:'172.24.10.0/24',routing:{routes:['172.24.30.25/32'],preserveSource:payload.preserve,protocols:payload.protocols}}}]
          return {ok:true,data:{id}}
        }
        if(method==='lan_plan')return {ok:true,data:{hash:'e'.repeat(64),review:[
          'id='+id,'device='+'2'.repeat(64),'peer='+peer,'revision=1','publish=true','host=10.90.2.1',
          'subnet=172.24.10.0/24','kind=classic mtu=1420','client=10.90.3.2','source=native protocols=standard lanInitiated=false',
          'returnRoute=10.90.3.2/32','route=172.24.30.25/32','172.24.10.0/24 dev br-lan via direct (172.24.10.0/24)',
          '172.24.30.25/32 dev br-lan via 172.24.10.2 (172.24.30.0/24)','egress='+'f'.repeat(64)].join('\n')}}
        if(method==='lan_start'){data.services[0].net.running=true;return {ok:true}}
        throw Error(method)
      }
    }}
    const view=new Function('view','rpc','ui','poll','L',source)({extend:x=>x},rpc,ui,{add(){}},{hasViewPermission:()=>true})
    document.querySelector('main').append(view.render(await view.load()))
  },{source,schema,zh})
  const btn=(en,cn)=>page.getByRole('button',{name:zh?cn:en,exact:true})
  const shot=(name,targets)=>guide(page,name+(zh?'-zh':''),targets)
  await btn('Share subnets','共享内网网段').click()
  await btn('Choose from router','从路由表选择').click()
  await page.getByRole('button',{name:/^172\.24\.10\.0/}).click()
  const field=page.locator('textarea')
  assert.equal(await field.inputValue(),'172.24.10.0/24')
  await field.fill('172.24.10.0/24, 172.24.30.25/32')
  await page.locator('summary').click()
  const keep=page.locator('details input[type=checkbox]').first()
  await keep.check()
  await shot('luci-subnets',[[field,'textbox','ne'], [page.getByRole('button',{name:/^172\.24\.10\.0/})], [keep], [btn('Review','核对共享'),'button','ne']])
  await btn('Review','核对共享').click()
  await btn('Save and review adapter','保存并核对网卡').click()
  const plan=page.locator('.awa-hops')
  await plan.waitFor()
  assert.match(await plan.innerText(),/returnRoute=10\.90\.3\.2\/32/)
  const pin=page.locator('.modal input[type=checkbox]')
  assert.equal(await pin.isChecked(),false)
  await page.setViewportSize({width:1080,height:790})
  await shot('luci-route-review',[[plan],[pin],[btn('Start adapter','启动网卡'),'button','ne']])
  await btn('Start adapter','启动网卡').click()
  await btn('Stop adapter','停止网卡').waitFor()
  const calls=await page.evaluate(()=>window.calls)
  assert.deepEqual(calls.map(item=>item.method),['lan_routes','lan_share','lan_plan','lan_start'])
  assert.equal(calls[1].inbound,false)
  assert.equal(calls[1].preserve,true)
  assert.equal(calls[1].protocols,'standard')
  assert.equal(calls[3].boot,false)
  assert.equal(calls[3].hash,'e'.repeat(64))
  await btn('Edit subnets','编辑网段').click()
  assert.equal(await field.inputValue(),'172.24.10.0/24, 172.24.30.25/32')
  assert.deepEqual(errors,[])
  await page.close()
}
try {
  await run(true)
  await run(false)
  console.log('LuCI English and Chinese route controls, review and RPC schema passed')
} finally{ await browser.close() }
