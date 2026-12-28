// Opt-in documentation captures. The UI tests create all profiles and centers
// in temporary directories. Draw numbered cues over real controls in the live
// page so the callouts move with the UI. Never capture a live user's session.
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { setTimeout as wait } from 'node:timers/promises'

export const guideDir=process.env.AWA_GUIDE_DIR
export async function guide(page,key,targets=[],full=false) {
  if(!guideDir) return
  mkdirSync(guideDir,{recursive:true})
  await page.bringToFront()
  await page.mouse.move(2,2)
  await wait(650)
  const boxes=[]
  for(const item of targets) {
    const [selector,role='button',position='nw']=Array.isArray(item)?item:[item]
    const loc=typeof selector==='object'&&'evaluate' in selector?selector:
      role==='caption'?page.getByText(selector,{exact:true}):
      role==='label'?page.getByLabel(selector,{exact:true}):
      (role==='textbox'?page.locator('[data-awaui-a11y]'):page).getByRole(role,{name:selector,exact:typeof selector==='string'})
    const el=loc.first()
    await el.waitFor({state:'attached',timeout:4500})
    const box=await el.evaluate(node=>{
      if(node.style.left && node.style.top && node.style.height && node.style.width &&
        node.style.left.endsWith('px') && node.style.width.endsWith('px')) {
        return ['left','top','width','height'].map(prop=>parseFloat(node.style[prop]))
      }
      const b=node.getBoundingClientRect()
      return [b.left,b.top,b.width,b.height]
    })
    if(box[2]<1 || box[3]<1 || !box.every(Number.isFinite))throw Error('Missing control in '+key)
    boxes.push({box,position})
  }
  if(boxes.length) await page.evaluate(items=>{
    const layer=document.createElement('div')
    layer.id='handbook-cues'
    layer.popover='manual'
    layer.setAttribute('aria-hidden','true')
    layer.style.cssText='all:initial;display:block;position:fixed;inset:0;pointer-events:none;background:transparent;overflow:visible;z-index:2147483647'
    const u=(n)=>Math.round(n)+'px'
    for(const [i,{box:[x,y,w,h],position}] of items.entries()) {
      const frame=document.createElement('div')
      frame.style.cssText='position:absolute;box-sizing:border-box;border:2.5px solid #ffbf56;border-radius:11px;box-shadow:0 0 0 1px #441d0880,0 2px 8px #100c0922'
      Object.assign(frame.style,{left:u(x-5),top:u(y-5),width:u(w+10),height:u(h+10)})
      const label=document.createElement('span')
      label.style.cssText='position:absolute;display:grid;place-items:center;width:27px;height:27px;font:bold 17px/1 Arial,sans-serif;letter-spacing:0;color:#211909;background:#ffca62;box-shadow:0 0 0 2px #382817,0 3px 7px #100c0944;border-radius:50%'
      const right=position.endsWith('e'),bottom=position.startsWith('s')
      label.style.left=u(Math.min(innerWidth-33,Math.max(5,(right?x+w:x)+(right?-7:-20))))
      label.style.top=u(Math.max(5,(bottom?y+h:y)+(bottom?-6:-21)))
      label.textContent=String(i+1)
      layer.append(frame,label)
    }
    document.body.append(layer)
    layer.showPopover()
  },boxes)
  try {
    await page.screenshot({path:join(guideDir,key+'.png'),fullPage:full,caret:'hide'})
  } finally {
    if(boxes.length) await page.evaluate(()=>document.getElementById('handbook-cues')?.remove())
  }
}
