'use strict'

const $ = selector => document.querySelector(selector)
const all = selector => Array.from(document.querySelectorAll(selector))
const zh = document.documentElement.lang === 'zh-CN'
const nav = $('#navigation')
const menu = $('.burger')
const more = $('#resources')
const lookup = $('#lookup')
const viewer = $('#viewer')
const search = $('#search')
const input = $('#lookup input')
const results = $('.results')

function toggleMenu(open) {
  nav.classList.toggle('active', open)
  menu.setAttribute('aria-expanded', String(open))
  if (!open) more.open = false
}
menu.onclick = () => {
  const open = !nav.classList.contains('active')
  toggleMenu(open)
  if (open) nav.querySelector('a').focus({preventScroll: true})
}
document.addEventListener('click', event => {
  if (menu.contains(event.target)) return
  if (!nav.contains(event.target) || event.target.closest('a')) toggleMenu(false)
})
document.addEventListener('focusin', event => {
  if (!nav.contains(event.target) && !menu.contains(event.target)) toggleMenu(false)
  else if (!more.contains(event.target)) more.open = false
})
matchMedia('(max-width: 1000px)').addEventListener('change', () => toggleMenu(false))
document.addEventListener('keydown', event => {
  if (event.isComposing || lookup.open || viewer.open) return
  if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
    event.preventDefault()
    openSearch()
  } else if (event.key === 'Escape') {
    if (more.open) {
      more.open = false
      more.querySelector('summary').focus()
    } else if (nav.classList.contains('active')) {
      toggleMenu(false)
      menu.focus()
    }
  }
})

let messageTimer
$('.copy').onclick = async function () {
  const command = $('.command code')
  const message = $('#message')
  clearTimeout(messageTimer)
  try {
    await navigator.clipboard.writeText(command.textContent)
    this.classList.add('done')
    message.textContent = zh ? '已复制命令' : 'Command copied'
  } catch {
    const range = document.createRange()
    range.selectNodeContents(command)
    getSelection().removeAllRanges()
    getSelection().addRange(range)
    message.textContent = zh ? '已选中，请手动复制' : 'Selected. Copy the command manually.'
  }
  messageTimer = setTimeout(() => {
    message.textContent = ''
    this.classList.remove('done')
  }, 1900)
}

// Keep tab focus and panel visibility in sync for touch and keyboard users.
const tabs = all('[role="tab"]')
function activate(tab) {
  for (const item of tabs) {
    const show = tab === item
    item.setAttribute('aria-selected', String(show))
    item.tabIndex = show ? 0 : -1
    document.getElementById(item.getAttribute('aria-controls')).hidden = !show
  }
}
activate(tabs[0])
tabs.forEach((tab, index) => {
  tab.onclick = () => activate(tab)
  tab.onkeydown = event => {
    const to = {ArrowLeft: (index + tabs.length - 1) % tabs.length,
      ArrowRight: (index + 1) % tabs.length, Home: 0, End: tabs.length - 1}[event.key]
    if (to === undefined) return
    event.preventDefault()
    activate(tabs[to])
    tabs[to].focus()
  }
})

all('.zoom').forEach(link => {
  link.setAttribute('aria-haspopup', 'dialog')
  link.onclick = event => {
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return
    event.preventDefault()
    const image = viewer.querySelector('img')
    image.src = link.href
    image.alt = link.querySelector('img').alt
    viewer.showModal()
  }
})
viewer.querySelector('img').onclick = () => {
  viewer.classList.toggle('actual')
  viewer.scrollTo(0, 0)
}
viewer.onclose = () => {
  viewer.classList.remove('actual')
  viewer.querySelector('img').removeAttribute('src')
}
for (const dialog of [viewer, lookup]) {
  dialog.addEventListener('click', event => {
    if (event.target !== dialog) return
    const {top, right, bottom, left} = dialog.getBoundingClientRect()
    if (event.clientX < left || event.clientX > right || event.clientY < top || event.clientY > bottom)
      dialog.close()
  })
}

const demo = $('.path-demo')
const routes = all('[data-route]')
routes.forEach(button => {
  button.onclick = () => {
    demo.dataset.path = button.dataset.route
    for (const route of routes) {
      const active = route === button
      route.setAttribute('aria-pressed', String(active))
      $('.' + route.dataset.route + '-text').hidden = !active
    }
  }
})

// The illustrations have no connection to a running agent. Stop their
// animations offscreen and while the browser tab is hidden.
if ('IntersectionObserver' in window) {
  const elements = [$('.hero'), demo]
  const visible = new Set()
  const update = () => elements.forEach(node =>
    node.classList.toggle('still', document.hidden || !visible.has(node)))
  const observer = new IntersectionObserver(entries => {
    for (const entry of entries) {
      if (entry.isIntersecting) visible.add(entry.target)
      else visible.delete(entry.target)
    }
    update()
  })
  elements.forEach(node => observer.observe(node))
  document.addEventListener('visibilitychange', update)
}

// Use the same generated, local index as the handbook, including on file://.
// Loading it on demand keeps the first screen independent of documentation size.
let indexPromise
function loadIndex() {
  return new Promise((resolve, reject) => {
    const script = document.createElement('script')
    script.src = zh ? 'search-zh-CN.js' : 'search.js'
    script.onload = () => Array.isArray(window.awaTopics) ? resolve(window.awaTopics) : reject()
    script.onerror = reject
    document.head.append(script)
  })
}

function notice(text) {
  const strong = document.createElement('strong')
  strong.textContent = text
  results.replaceChildren(strong)
}
let active = -1
function highlight(i) {
  const links = results.querySelectorAll('a')
  if (!links.length) return
  links[active]?.classList.remove('active')
  active = (i + links.length) % links.length
  links[active].classList.add('active')
  links[active].scrollIntoView({block: 'nearest', behavior: 'instant'})
}

async function findTopics() {
  const value = input.value
  const q = value.trim().toLowerCase()
  let pages
  try {
    indexPromise ??= loadIndex()
    pages = await indexPromise
  } catch {
    indexPromise = null
    notice(zh ? '索引加载失败，请浏览全部章节。' : 'Index unavailable. Browse all chapters below.')
    return
  }
  if (!lookup.open || value !== input.value) return
  results.replaceChildren()
  const words = q.split(/\s+/)
  const score = page => {
    const title = page.title.toLowerCase()
    const text = title + ' ' + page.body.toLowerCase()
    if (!words.every(word => text.includes(word))) return -1
    if (!q) return 0
    return (title.includes(q) ? 5 : 0) + words.filter(word => title.includes(word)).length
  }
  const matches = pages.map(page => ({page, rank:score(page)}))
    .filter(item => item.rank >= 0).sort((a,b) => b.rank - a.rank)
  if (!matches.length) {
    notice(zh ? '没有找到相关章节，试试「扫码」或「中继」。' : 'No matches. Try “pair” or “relay”.')
    return
  }
  for (const {page} of matches) {
    const link = document.createElement('a')
    const title = document.createElement('b')
    const subtitle = document.createElement('span')
    const index = page.body.toLowerCase().indexOf(words[0])
    const start = Math.max(0, index - (zh ? 10 : 25))
    title.textContent = page.title
    subtitle.textContent = (start ? '…' : '') + page.body.slice(start, start + (zh ? 65 : 125)).replace(/[*`#]/g, '') + '…'
    link.href = page.name
    link.append(title, subtitle)
    results.append(link)
  }
  active = -1
  results.scrollTop = 0
  highlight(0)
}
function openSearch() {
  toggleMenu(false)
  input.value = ''
  notice(zh ? '正在读取手册…' : 'Loading handbook…')
  lookup.showModal()
  input.focus()
  findTopics()
}
search.onclick = openSearch
if (/Mac|iPad|iPhone/.test(navigator.platform)) $('kbd').textContent = '⌘ K'
input.oninput = findTopics
input.onkeydown = event => {
  if (event.isComposing) return
  if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
    event.preventDefault()
    highlight(active + (event.key === 'ArrowDown' ? 1 : -1))
  } else if (event.key === 'Enter') {
    event.preventDefault()
    results.querySelector('a.active')?.click()
  }
}
