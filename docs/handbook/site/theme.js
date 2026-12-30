// Run before paint. An explicit language URL wins over a previous choice.
(() => {
  const root = document.documentElement
  const current = root.lang
  const isHome = root.hasAttribute('data-home')
  const system = window.matchMedia('(prefers-color-scheme: dark)')
  const read = key => { try { return localStorage.getItem('ac.' + key) } catch { return null } }
  const save = (key, value) => { try { localStorage.setItem('ac.' + key, value) } catch {} }
  let theme = read('theme')

  // Local pages can have opaque origins, which block web fonts in some browsers.
  if (isHome) {
    if (location.protocol === 'file:') root.dataset.offline = ''
    else {
      const font = document.createElement('link')
      Object.assign(font, {rel: 'preload', href: 'site/geist.woff2', as: 'font', type: 'font/woff2', crossOrigin: 'anonymous'})
      document.head.append(font)
    }
  }

  if (isHome && current === 'en') {
    // The old handbook at / is still reachable from existing section bookmarks.
    const old = ['#which-mode-should-i-use', '#by-task', '#how-to-tell-the-steps-apart', '#offline']
    if (old.includes(location.hash)) {
      location.replace('guide.html' + location.search + location.hash)
      return
    }
    if (location.pathname.endsWith('/') && read('lang') === 'zh-CN') {
      location.replace('zh-CN.html' + location.search + location.hash)
      return
    }
  }

  function paint() {
    const dark = theme === 'dark' || (theme !== 'light' && system.matches)
    root.dataset.theme = dark ? 'dark' : 'light'
    const button = document.getElementById('theme')
    if (!button) return
    button.title = current === 'zh-CN'
      ? (dark ? '切换到浅色主题' : '切换到深色主题')
      : (dark ? 'Switch to light theme' : 'Switch to dark theme')
    button.setAttribute('aria-label', button.title)
  }
  paint()
  system.addEventListener('change', paint)
  window.addEventListener('pageshow', () => { theme = read('theme'); paint() })
  document.addEventListener('DOMContentLoaded', () => {
    paint()
    document.getElementById('theme').addEventListener('click', () => {
      theme = root.dataset.theme === 'dark' ? 'light' : 'dark'
      save('theme', theme)
      paint()
    })
    const language = document.querySelector('a.lang')
    language.addEventListener('click', () => {
      save('lang', language.lang)
      if (isHome) language.hash = location.hash
    })
  })
})()
