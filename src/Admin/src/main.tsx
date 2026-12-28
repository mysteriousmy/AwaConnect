import { useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Activity, ArrowRight, Cable, Check, ChevronRight, Clock3, FileClock, Gauge, HardDrive,
  KeyRound, LayoutGrid, LogOut, Monitor, Moon, Network, Plus, RefreshCw, Server, Settings,
  ShieldCheck, Sun, Terminal, UserPlus, Users } from 'lucide-react'
import { change, clock, duration, expire, request, short, size, useCenter } from './model'
import type { Center, Connection, Device, Site } from './model'
import { Brand, Button, CopyButton, Modal, Notice, StatusDot } from './ui'
import { Devices, DeviceDialog, InviteDialog } from './Devices'
import { Topology, Sessions, Traffic } from './Network'
import { Events, LimitsDialog, RelayConfig, Settings as InstanceSettings } from './Management'
import './components/arc/foundation.css'
import './style.css'
import { Setup, PasswordField } from './Setup'
import './setup.css'
import { Personal } from './Personal'

const pages = {
  overview: { label: '网络概览', mobile: '概览', icon: LayoutGrid },
  devices: { label: '设备管理', mobile: '设备', icon: Monitor },
  topology: { label: '网络拓扑', mobile: '拓扑', icon: Network },
  relay: { label: '中继服务', mobile: '中继', icon: Cable },
  audit: { label: '审计日志', mobile: '日志', icon: FileClock },
  settings: { label: '实例设置', mobile: '设置', icon: Settings },
}
type Page = keyof typeof pages
const keys = Object.keys(pages) as Page[]
type Dialog = 'invite' | 'cancel' | 'limits' | { device: Device } | { stop: Connection } | null

// Decorative illustration, independent of authenticated network state.
function Circuit() {
  return <svg className="circuit" aria-hidden="true" viewBox="0 0 720 590" fill="none">
    <defs>
      <linearGradient id="ring" x1="0" y1="0" x2="1" y2="1"><stop stopColor="#55ffeb"/><stop offset=".7" stopColor="#478dfe"/><stop offset="1" stopColor="#697aff"/></linearGradient>
      <linearGradient id="pane" x1=".25" y1="0" x2=".8" y2="1"><stop stopColor="#224973"/><stop offset=".46" stopColor="#163652"/><stop offset="1" stopColor="#123253"/></linearGradient>
      <linearGradient id="wall"><stop stopColor="#286889"/><stop offset=".5" stopColor="#123959"/><stop offset=".51" stopColor="#0f273f"/><stop offset="1" stopColor="#233c60"/></linearGradient>
      <radialGradient id="light"><stop stopColor="#24dcef" stopOpacity=".5"/><stop offset="1" stopColor="#427bfa" stopOpacity="0"/></radialGradient>
      <g id="layer" strokeLinejoin="round"><path d="M-108 0V18L0 78L108 18V0" fill="url(#wall)" stroke="#4892c5"/>
        <path d="M0 -60L108 0L0 60L-108 0Z" fill="url(#pane)" stroke="url(#ring)" strokeWidth="1.8"/>
        <path d="M-76 27l32 18" stroke="#62faec" strokeWidth="3" strokeLinecap="round"/>
        <path d="M81 24l-10 5m-4 2-6 3" stroke="#668cff" strokeWidth="3" strokeLinecap="round"/>
      </g>
    </defs>
    <ellipse cx="360" cy="333" rx="330" ry="211" fill="url(#light)"/>
    <g stroke="url(#ring)" strokeWidth=".9">
      {[120,148,185,227,271,300,324].map((r,i) => <ellipse key={r} cx="360" cy="334" rx={r} ry={r*.525}
        strokeDasharray={i%2 ? '3 6' : undefined} opacity={.62 - i*.068}/>)}
    </g>
    <g className="stars">{Array.from({length:76},(_,i) =>
      <circle key={i} fill={i%3 ? '#64f4f7' : '#8a9dff'} opacity={.14 + i%7*.075}
        cx={(i*319+25)%676+20} cy={(i*i*87)%415+67} r={i%4===0?1.6:.8}/>)}</g>
    {[[95,255],[228,436],[541,433],[632,286],[512,210],[230,206]].map(([x,y],i) =>
      <g key={x} stroke={i%3 ? '#67dfea' : '#82a3ff'}>
        <path className="beam" d={`M${x} ${y}L360 334`} strokeDasharray="3 5" opacity=".5"/>
        <ellipse cx={x} cy={y} rx={17} ry={9} opacity=".55"/>
        <path d={`M${x} ${y}v-${27+i*6}`} opacity=".6"/>
        <circle cx={x} cy={y-27-i*6} r="10" opacity=".2"/><circle cx={x} cy={y-27-i*6} r="4" fill="#88fbff"/>
      </g>)}
    <ellipse cx="360" cy="328" rx="149" ry="78" fill="#10e1f0" opacity=".07"/>
    <g className="floating">
      {[303,268,233].map(y => <use key={y} href="#layer" transform={`translate(360 ${y})`}/>)}
      <g transform="translate(360 230) scale(1 .6) rotate(-30)" strokeLinecap="round" strokeLinejoin="round">
        <path d="M-38 28L0-38 38 28H17M-38 28H-14L0 4" stroke="#78faeb" strokeWidth="10"/>
        <circle cx="1" cy="5" r="8" fill="white"/>
      </g>
      {[0,1,2].map(i => <path key={i} d={`M${329+i*31} 180v-${40+i*19}`} stroke="url(#ring)" opacity=".66" strokeDasharray="2 5"/>)}
    </g>
  </svg>
}

function SignIn({site, installed}: {site: Site; installed: boolean}) {
  const [account,setAccount] = useState('')
  const [password,setPassword] = useState('')
  const [withCode,setWithCode] = useState(!site.passwordEnabled)
  const { login, error, busy, expires, refresh, logout } = useCenter()
  const [code, setCode] = useState('')
  const command = './awaconnect-server admin-code'
  return <main className="entry">
    <div className="entry-content">
      <div className="entry-art"><Brand title={site.title}/><Circuit/><div className="entry-caption"><ShieldCheck size={17}/>私有网络 · 自托管中心</div></div>
      <section className="entry-form">
        <div className="chip login-key"><KeyRound/></div>
        <h1>{expires ? '正在连接中心' : '登录管理中心'}</h1>
        <p>{expires ? '正在读取设备和网络状态。' : withCode ? '使用服务器生成的一次性登录码验证身份。' :
          installed ? '初始化完成，请使用刚创建的超级管理员账号登录。' : '使用超级管理员账号登录。'}</p>
        <Notice text={error}/>
        {!expires ? <form onSubmit={e => {
          e.preventDefault()
          void login(withCode ? {code: code.trim().toLowerCase()} : {account: account.trim(),password})
        }}>
          {withCode ? <label>一次性登录码
            <input type="password" autoFocus name="code" autoComplete="one-time-code" placeholder="粘贴登录码" value={code}
              required maxLength={64} spellCheck={false} onChange={e => setCode(e.target.value)}/>
          </label> : <>
            <label>管理员账号<input autoFocus name="username" required spellCheck={false} autoCapitalize="none" autoComplete="username"
              placeholder="输入账号" value={account} maxLength={48} onChange={e => setAccount(e.target.value)}/></label>
            <PasswordField label="登录密码" value={password} set={setPassword} current/>
          </>}
          <Button type="submit" loading={busy} disabled={busy || (withCode ? !code.trim() : !account.trim() || !password)} size="lg">进入控制台 <ArrowRight size={17}/></Button>
        </form> : error && <div className="inline"><Button onClick={refresh}>重新连接</Button><Button variant="secondary" onClick={logout}>退出</Button></div>}
        {!expires && site.passwordEnabled && <button className="more alternate" disabled={busy} onClick={() => {
          setWithCode(!withCode);setPassword('');setCode('');useCenter.setState({error:''})
        }}>{withCode ? '使用账号密码登录' : '使用本机一次性登录码'}</button>}
        {!expires && withCode && <details className="help"><summary><Terminal size={15}/>如何获取登录码 <ChevronRight size={14}/></summary>
          <p>在启动中心的目录执行。自定义目录请加 --data 路径。登录码 90 秒内有效。</p>
          <div className="cmd"><code>{command}</code><CopyButton label="复制命令" iconOnly value={command} variant="plain"/></div>
        </details>}
      </section>
    </div>
  </main>
}

function Summary({data, go}: {data: Center; go: (p: Page) => void}) {
  const net = data.network
  const relays = net.connections.filter(f => f.relayId).length
  const direct = net.connections.filter(f => f.state === 'grant').length
  const total = data.devices.filter(d => d.state === 'approved').length
  const stats = [
    { icon: Users, name: '在线设备', value: net.online.length, info: '已批准 ' + total + ' 台', theme: 'teal', page: 'devices' },
    { icon: Activity, name: '网络会话', value: net.connections.length, info: '直连许可 ' + direct + ' 条', theme: 'blue', page: 'topology' },
    { icon: Cable, name: '中继占用', value: relays, info: data.config.relay ? '并发上限 ' + data.config.maxRelays : '已关闭', theme: 'violet', page: 'relay' },
    { icon: HardDrive, name: '累计转发', value: size(net.bytes), info: '自本次启动以来', theme: 'orange', page: 'relay' },
  ] as const
  return <div className="stats">{stats.map(s => <button key={s.name} className="panel stat" onClick={() => go(s.page)}>
    <span className={'chip ' + s.theme}><s.icon size={19}/></span>
    <span className="stat-label">{s.name}</span>
    <strong>{s.value}</strong><small>{s.info}</small>
  </button>)}</div>
}

const currentPage = () => keys.find(k => '#' + k === location.hash) ?? 'overview'
function Console({data}: {data: Center}) {
  const { logout, error, updated, toast, refresh, syncing, expires, personal } = useCenter()
  const [simple,setSimple] = useState(()=>{
    if (location.hash==='#personal') return true
    if (keys.some(k=>'#'+k===location.hash)) return false
    return !!personal?.account || !!personal?.restoring?.length || !!personal?.members.length || (!!data.account && data.devices.length===0)
  })
  function view(next:boolean) {
    history.replaceState(null,'',next?'#personal':'#overview')
    setSimple(next);setPage('overview');setDialog(null);window.scrollTo(0,0)
  }
  const [page,setPage] = useState<Page>(currentPage)
  const [dialog,setDialog] = useState<Dialog>(null)
  const [pending, setPending] = useState(false)
  const [light,setLight] = useState(document.documentElement.dataset.theme === 'light')
  const active = data.devices.filter(d => d.state === 'pending').length
  const close = () => setDialog(null)
  function go(name: Page, onlyPending = false) {
    setPending(onlyPending)
    if (page !== name) location.hash = name
  }
  useEffect(() => {
    const move = () => {setSimple(location.hash==='#personal');setPage(currentPage());setDialog(null);window.scrollTo(0,0)}
    window.addEventListener('hashchange',move)
    return () => window.removeEventListener('hashchange',move)
  },[])
  useEffect(() => { document.title = (simple ? '我的设备' : pages[page].label) + ' · ' + data.title },[page,data.title,simple])
  function theme() {
    document.documentElement.dataset.theme = light ? 'dark' : 'light'
    setLight(!light)
  }
  const invite = () => setDialog('invite')
  const open = (device: Device) => setDialog({ device })
  const net = data.network
  if(simple&&personal)return <Personal data={data} view={personal} light={light} theme={theme} advanced={()=>view(false)}/>
  return <div className="shell">
    <aside>
      <Brand title={data.title}/>
      <div className="nav-label">中心管理</div>
      <nav aria-label="主导航">{keys.map(k => {
        const p = pages[k]
        return <button key={k} className={k === page ? 'selected' : ''} aria-current={k === page ? 'page' : undefined} onClick={() => go(k)}>
          <p.icon size={18}/><span>{p.label}</span><span className="mobile">{p.mobile}</span>
          {k === 'devices' && active > 0 && <b>{active}</b>}
        </button>
      })}</nav>
      <div className="aside-bottom">
        <div className="identity"><span className="chip blue"><Server size={17}/></span><div><b>中心实例</b><code>{short(data.fingerprint)}</code></div></div>
        <div className="version">v{data.version}</div>
      </div>
    </aside>
    <div className="work">
      <header>
        <div className="breadcrumb"><LayoutGrid size={16}/> 中心管理 <ChevronRight size={14}/><strong>{pages[page].label}</strong></div>
        <Brand title={data.title}/>
        <div className="actions">
          <button className="switch-view" onClick={()=>view(true)} aria-label="个人模式"><Users size={16}/><span>个人模式</span></button>
          <span className="sync">{error ? '更新中断' : clock(updated/1000) + ' 更新'}</span>
          <button className="icon" title="刷新数据" aria-label="刷新数据" onClick={refresh} disabled={syncing}><RefreshCw size={16} className={syncing ? 'spin' : ''}/></button>
          <button className="icon" title="切换主题" aria-label="切换主题" onClick={theme}>{light ? <Moon size={17}/> : <Sun size={18}/>}</button>
          <div className="separator"/>
          <button className="logout" onClick={logout} title="退出登录" aria-label="退出登录"><LogOut size={16}/><span>退出</span></button>
        </div>
      </header>
      <main className="content">
        <div className="headline">
          <div><h1>{pages[page].label}</h1>
            <div className="subhead"><StatusDot status={error ? 'busy' : net.ready ? 'online' : 'degraded'} label={error ? '连接中断' : net.ready ? '运行正常' : '服务未就绪'} size="sm"/>
              <span>·</span><code title={data.config.endpoint}>{data.config.endpoint}</code></div>
          </div>
          {['overview','devices','topology'].includes(page) && <Button onClick={invite}><Plus size={17}/>邀请设备</Button>}
          {page === 'relay' && <span className="uptime"><Gauge size={15}/>{data.config.relay ? '中继已开启' : '中继已关闭'}</span>}
          {page === 'audit' && <span className="uptime"><Clock3 size={15}/>本地时间</span>}
        </div>
        <Notice text={error}/>
        {!!personal?.requests.length && <button className="pending" onClick={()=>view(true)}><UserPlus size={16}/>{personal.requests.length} 台个人设备等待核对确认码<ChevronRight size={16}/></button>}
        {page === 'overview' && active > 0 && !personal?.requests.length && <button className="pending" onClick={() => go('devices',true)}><UserPlus size={16}/>{active} 台设备正在等待审批 <ChevronRight size={16}/></button>}
        {expires - data.now < 180 && <Notice text={'会话将在 ' + duration(Math.max(0,expires-data.now)) + '内到期。'}/>}
        <div className="stack reveal" key={page}>
          {page === 'overview' && <>
            <Summary data={data} go={go}/>
            <div className="two wide">
              <Topology data={data} open={open} invite={invite} expand={() => go('topology')}/>
              <Traffic data={data} expand={() => go('relay')}/>
            </div>
            <div className="two wide">
              <Devices data={data} open={open} invite={invite} all={() => go('devices')}/>
              <Events data={data} all={() => go('audit')}/>
            </div>
          </>}
          {page === 'devices' && <Devices key={String(pending)} data={data} open={open} invite={invite} pending={pending} cancel={() => setDialog('cancel')}/>}
          {page === 'topology' && <><Topology data={data} open={open} invite={invite}/><Sessions data={data}/></>}
          {page === 'relay' && <><div className="two"><Traffic data={data}/><RelayConfig data={data} edit={() => setDialog('limits')}/></div>
            <Sessions data={data} stop={stop => setDialog({stop})}/></>}
          {page === 'audit' && <Events data={data}/>}
          {page === 'settings' && <InstanceSettings data={data} expires={expires} lock={logout}/>}
        </div>
        <footer><span><Clock3 size={14}/>已运行 {duration(net.uptime)}</span><span> AwaConnect · {data.version}</span></footer>
      </main>
    </div>
    {dialog === 'invite' && <InviteDialog data={data} close={close}/>}
    {dialog === 'limits' && <LimitsDialog config={data.config} close={close}/>}
    {dialog === 'cancel' && <Modal title="作废全部邀请" danger submit="全部作废" close={close} action={async () => {
      await change('invitations/cancel', {}, '未使用的邀请已全部作废'); close()
    }}><p>所有尚未兑换的邀请都将失效，包括刚刚生成的邀请。已提交的申请需要单独处理。</p></Modal>}
    {dialog && typeof dialog === 'object' && ('device' in dialog ? <DeviceDialog device={dialog.device} data={data} close={close}/> :
      <Modal title="结束中继会话" danger close={close} submit="结束会话" action={async () => {
        await change('relay/stop', {reference: dialog.stop.relayId}, '中继已结束');close()
      }}><p>结束 {short(dialog.stop.source)} 到 {short(dialog.stop.target)} 的 {dialog.stop.protocol.toUpperCase()} 中继将断开这条连接。设备仍可申请新许可。</p></Modal>)}
    {toast && <div className="toast" role="status"><Check size={17}/>{toast}</div>}
  </div>
}

function Entry() {
  const [site,setSite] = useState<Site | null>(null)
  const [installed,setInstalled] = useState(false)
  const [failure,setFailure] = useState('')
  useEffect(() => {
    let active = true
    request<Site>('site').then(info => {if (active) setSite(info)})
      .catch(e => {if (active) setFailure(e.message)})
    return () => {active = false}
  },[])
  useEffect(() => {
    if (site) document.title = (site.setup ? '初始化中心' : '登录管理中心') + ' · ' + site.title
  },[site])
  if (!site) return <main className="entry"><div className="stack"><Brand/>
    {failure && <><Notice text={failure}/><Button onClick={() => window.location.reload()}>重新连接</Button></>}
  </div></main>
  return site.setup ? <Setup site={site} artwork={<Circuit/>} ready={info=>{setInstalled(true);setSite(info)}}/> :
    <SignIn site={site} installed={installed}/>
}

function App() {
  const { data, expires, refresh } = useCenter()
  useEffect(() => {
    if (!expires) {
      document.documentElement.dataset.theme = 'dark'
      return
    }
    const tick = () => {
      if (!document.hidden && !useCenter.getState().syncing) void refresh()
    }
    const id = setInterval(tick, 3000)
    document.addEventListener('visibilitychange',tick)
    return () => { clearInterval(id);document.removeEventListener('visibilitychange',tick) }
  },[expires,refresh])
  useEffect(() => {
    if (!data || !expires) return
    const deadline = setTimeout(expire, Math.max(0,expires - data.now)*1000)
    return () => clearTimeout(deadline)
  },[data,expires])
  return data ? <Console data={data}/> : <Entry/>
}

createRoot(document.getElementById('root')!).render(<App/>)
