'use strict'
const $=s=>document.querySelector(s), all=s=>[...document.querySelectorAll(s)]
const zh=document.documentElement.lang==='zh-CN'
const nav=$('nav'), menu=$('#menu'), box=$('dialog'), input=$('input')
function toggle(show){nav.classList.toggle('visible',show);menu.setAttribute('aria-expanded',String(show))}
menu.onclick=()=>toggle(!nav.classList.contains('visible'))
document.addEventListener('click',e=>{if(!nav.contains(e.target)&&!menu.contains(e.target))toggle(false)})
document.addEventListener('keydown',e=>{if(e.key==='Escape')toggle(false)})
all('figure img').forEach(img=>{
  const caption=document.createElement('figcaption')
  caption.textContent=img.alt
  const screen=img.closest('.screen')
  if(screen)screen.after(caption);else img.after(caption)
  img.tabIndex=0
  img.setAttribute('role','button')
  img.onclick=()=>{
    const original=box.querySelector('.screen, img')
    const contents=(screen||img).cloneNode(true)
    const preview=screen?contents.querySelector('img'):contents
    preview.loading='eager'
    preview.removeAttribute('tabindex')
    preview.removeAttribute('role')
    original.replaceWith(contents)
    box.showModal()
  }
  img.onkeydown=e=>{if(['Enter',' '].includes(e.key)){e.preventDefault();img.click()}}
})
box.onclick=e=>{if(e.target.tagName==="IMG"&&matchMedia("(max-width:590px)").matches)box.classList.toggle("full");else box.close()}
box.onclose=()=>{box.classList.remove('full');box.scrollTo(0,0)}
all('pre').forEach(pre=>{
  if(!navigator.clipboard)return
  const section=document.createElement('div'), button=document.createElement('button')
  section.className='block'
  pre.replaceWith(section)
  const label=zh?'复制':'Copy'
  button.textContent=label
  button.onclick=async()=>{
    try{await navigator.clipboard.writeText(pre.innerText.trimEnd());button.textContent=zh?'已复制':'Copied'}
    catch{button.textContent=zh?'请手动复制':'Select to copy'}
    setTimeout(()=>button.textContent=label,1800)
  }
  section.append(pre,button)
})
// Only include a table or code sample in tab order when it actually scrolls.
const panels=all('article pre,article .matrix')
function scrollFocus(el){
  if(el.scrollWidth>el.clientWidth)el.tabIndex=0
  else el.removeAttribute('tabindex')
}
panels.forEach(scrollFocus)
if('ResizeObserver' in window){
  const resizes=new ResizeObserver(entries=>entries.forEach(entry=>scrollFocus(entry.target)))
  panels.forEach(panel=>resizes.observe(panel))
}
const heads=all('article h2'), anchors=all('aside a[href^="#"]')
function position(){
  const current=heads.filter(h=>h.getBoundingClientRect().top<145).at(-1)||heads[0]
  anchors.forEach(a=>a.classList.toggle('active',a.hash==='#'+encodeURIComponent(current?.id)))
}
document.addEventListener('scroll',position,{passive:true})
position()
function searchIndex(){
  const filename=zh?'search-zh-CN':'search'
  if(location.protocol!=='file:')return fetch(filename+'.json').then(r=>r.json())
  return new Promise((resolve,reject)=>{
    const local=document.createElement('script')
    local.src=filename+'.js'
    local.onload=()=>Array.isArray(window.awaTopics)?resolve(window.awaTopics):reject(new Error('Index missing'))
    local.onerror=reject
    document.head.append(local)
  })
}
let index
const results=$('.results'),links=$('#links')
input.oninput=async()=>{
  const q=input.value.trim().toLowerCase()
  links.hidden=!!q;results.hidden=!q;results.replaceChildren()
  if(!q)return
  try{
    index??=searchIndex()
    const pages=await index
    if(q!==input.value.trim().toLowerCase())return
    for(const page of pages){
      const match=page.body.toLowerCase().indexOf(q)
      if(match===-1&&!page.title.toLowerCase().includes(q))continue
      const a=document.createElement('a'),snippet=document.createElement('small')
      a.href=page.name;a.textContent=page.title
      const start=Math.max(match-21,0)
      snippet.textContent=(start?'…':'')+page.body.slice(start,start+(zh?45:85)).replace(/[*`#]/g,'')+'…'
      a.append(snippet);results.append(a)
    }
    if(!results.childNodes.length)results.textContent=zh?'没有匹配的章节':'No matching topics'
  }catch{index=undefined;links.hidden=false}
}
