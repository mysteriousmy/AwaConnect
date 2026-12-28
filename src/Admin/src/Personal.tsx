import { useEffect, useRef, useState } from 'react'
import { ArrowRight, Check, ChevronRight, CirclePause, Clock3, Crown, Download, Gamepad2,
  Laptop, LogOut, Monitor, Moon, Network, Plus, RefreshCw, Server, Settings2, Shield,
  ShieldCheck, ShieldOff, Smartphone, Sun, UserRound, X } from 'lucide-react'
import { ScanCode, approvalImage, encodeText } from './ScanCode'
import { change, short, useCenter, when } from './model'
import type { Center, Device } from './model'
import { Brand, Button, CopyButton, Modal, Notice, StatusDot } from './ui'
import { PasswordField, validateOwner } from './Setup'
import './personal.css'

type Join = {id: string; name: string; expires: number}
type Kind = 'stream' | 'desktop' | 'tcp' | 'udp' | 'ip' | 'mesh' | 'nas' | 'lan'
type Share = {id: string; kind: Kind; name: string; enabled: boolean; expires: number; allow: string[]
  offline: {peer: string; days: number; until: number}[]}
type Stop = { device: string; mapping: string; requested: number; reference: string }
type Report = { id: string; virtualIp: string; at: number; members: string[]; items: Share[] }
export type PersonalView = {
  enabled: boolean; account: string; manager: string; members: string[]; requests: Join[]; reports: Report[]; stops: Stop[]
  restoring: string[]; card: {title: string; endpoint: string; root: string; instance: string}
}
type Dialog = 'account' | 'add' | 'lock' | {review: Join; deny?: boolean} | {revoke: Device} | {manager: Device}
  | {transfer: Device; ticket?: {code:string; expires:number}} | 'existing'
  | {restore:Device; deny?:boolean} | {stop: Share; device: string} | {detail: Device} | null
const kinds = {stream:'游戏串流',desktop:'远程桌面',tcp:'TCP',udp:'UDP',ip:'双机组网',mesh:'多设备组网',nas:'单台内网设备',lan:'家庭网段'}
function icon(name: string) {
  return /手机|phone|android|pixel|ipad/i.test(name) ? Smartphone :
    /路由|网关|wrt|nas|服务器/i.test(name) ? Server : /book|笔记本/i.test(name) ? Laptop : Monitor
}

function DeviceSetup({view,close}: {view:PersonalView;close:()=>void}) {
  const encoded = encodeText(JSON.stringify(view.card))
  const card = 'awacenter1.' + encoded
  const login = view.account ? 'awalogin1.' + encodeText(view.account) + '.' + encoded : card
  const domain = location.protocol === 'https:' ? location.origin : ''
  const local = /^https:\/\/(127\.|localhost[/:]|\[::1\])/.test(view.card.endpoint)
  return <Modal title="添加设备" close={close}>
    <ol className="steps">
      <li><b>在新设备打开 AwaConnect</b><p>用首页的「扫一扫」识别下方二维码，也可以在「个人登录」中手动填写。</p>
        <ScanCode value={login} file="login" title="中心登录" hint="自动填写中心名片和设备账号。请核对中心指纹后输入密码。"/>
        {domain && <div className="copyline"><code>{domain}</code><CopyButton variant="plain" label="复制中心网址" iconOnly value={domain}/></div>}
        <div className="mini-controls">
          <CopyButton variant="plain" label="复制中心名片" value={card}/>
          <a download="AwaConnect.awacenter" href={'data:text/plain;charset=utf-8,' + encodeURIComponent(card)}><Download size={14}/>保存</a>
        </div>
      </li>
      <li><b>用设备账号登录</b><div className="copyline"><code>{view.account}</code>
        <CopyButton variant="plain" label="复制设备账号" iconOnly value={view.account}/></div></li>
      <li><b>{view.manager ? '用管理设备扫码确认' : '确认第一台管理设备'}</b>
        <p>{view.manager
          ? '在新设备点「显示确认二维码」，用管理手机扫描，核对名称和指纹后点「确认加入」。也能在后台输入 8 位确认码。'
          : '建议先添加自己的手机。在后台确认申请时，勾选「允许这台设备确认以后的加入申请」。以后添加电脑就能用手机扫码确认。'}</p></li>
    </ol>
    <details><summary>使用命令行添加设备</summary>
      <p>展开并保存上方二维码图片，将它放到新设备的当前目录。依次运行以下命令。</p>
      {['awaconnect start','awaconnect auth AwaConnect-login.png','awaconnect ls'].map(cmd=>
        <div className="copyline" key={cmd}><code>{cmd}</code><CopyButton variant="plain" label={'复制 '+cmd} iconOnly value={cmd}/></div>)}
      <p>核对下方中心指纹，按提示输入设备密码。在这里批准申请，或在已有管理设备上确认。</p>
      <small>命令行登录可使用二维码图片或管理域名。设备连接地址只用于后台通信。</small>
    </details>
    {local && <Notice text="设备连接地址目前只允许本机访问。跨设备使用前，请在高级模式检查中心地址和监听网卡。"/>}
    <details><summary>核对中心身份</summary><p>{view.card.endpoint}</p><code className="pem">{view.card.instance}</code></details>
    <Button type="button" onClick={close}>返回我的设备<ArrowRight size={16}/></Button>
  </Modal>
}

function AccountDialog({data,view,close,add,lock}: {data:Center;view:PersonalView;close:()=>void;add:()=>void;lock:()=>void}) {
  const [draft,set] = useState({account:view.account,password:'',repeat:''})
  const save = async () => {
    validateOwner(draft,false)
    if(draft.account.toLowerCase()===data.account.toLowerCase()) throw Error('请为设备使用与管理员不同的账号。')
    await change('personal/account',{account:draft.account,password:draft.password},'设备账号已保存')
    if (view.enabled) close()
    else {await useCenter.getState().refresh();add()}
  }
  return <Modal title={view.enabled ? '管理设备账号' : '设置设备账号'} close={close} action={save}
    submit={view.enabled ? '保存新密码' : '保存并添加设备'}>
    <p>你自己的电脑和手机都用这个账号登录。请设置独立密码，管理后台仍使用原来的超级管理员账号。</p>
    <label>设备账号<input required autoComplete="username" maxLength={48} placeholder="例如 myhome"
      autoCapitalize="none" value={draft.account} onChange={e=>set({...draft,account:e.target.value})}/></label>
    <PasswordField label={view.enabled ? '新设备密码' : '设备密码'} value={draft.password} set={password=>set({...draft,password})}/>
    <small>15 至 128 个字符。可使用容易记住的长短语。</small>
    <PasswordField label="再次输入设备密码" value={draft.repeat} set={repeat=>set({...draft,repeat})}/>
    {view.enabled && <><p>修改密码会清除待确认的申请。已批准的设备仍可连接。</p>
      <button type="button" className="red-link" onClick={lock}><CirclePause size={15}/>暂停新设备登录</button></>}
  </Modal>
}

function ReviewDialog({candidate,manager,close,deny,center}: {candidate: Join;manager:boolean;close:()=>void;deny:boolean;center:string}){
  const [code,setCode]=useState('')
  const [allow,setAllow]=useState(false)
  const [reading,read]=useState(false)
  const [problem,report]=useState('')
  const picker=useRef<HTMLInputElement>(null)
  async function load(file?: File) {
    if (!file || reading) return
    read(true)
    report('')
    setCode('')
    try { setCode(await approvalImage(file,center,candidate.id)) }
    catch (e) { report((e as Error).message || '无法识别，请输入确认码。') }
    finally { read(false) }
  }
  async function save(){
    if (reading || (!deny && !/^\d{8}$/.test(code))) throw Error('请输入新设备上显示的 8 位确认码。')
    await change('personal/review',{id:candidate.id,code,approve:!deny,manager:!deny&&allow},deny ? '已拒绝申请':'已确认设备')
    close()
  }
  return <Modal title={deny?'拒绝加入申请':'确认新设备'} action={save} submit={deny?'拒绝申请':'确认加入'} danger={deny} close={close}>
    <div className="p-ident"><Monitor/><div><b>{candidate.name}</b><code>{short(candidate.id)}</code></div></div>
    {deny ? <p>此设备的密钥将被拒绝。其他设备和共享不会受到影响。</p> : <>
      <label>新设备上的 8 位确认码<input className="digits" required inputMode="numeric" autoComplete="one-time-code"
        pattern="[0-9]{8}" value={code} maxLength={9} autoFocus placeholder="0000 0000" readOnly={reading}
        onChange={e=>{report('');setCode(e.target.value.replace(/\D/g,'').slice(0,8))}}/></label>
      <input ref={picker} hidden type="file" accept="image/png" onChange={e=>{
        const file=e.target.files?.[0]
        e.target.value=''
        void load(file)
      }}/>
      <Button variant="secondary" type="button" disabled={reading} onClick={()=>picker.current?.click()}>
        {reading?'正在本地识别…':'从图片识别确认二维码'}
      </Button>
      <Notice text={problem}/>
      <p>请在新设备上核对指纹。图片只在当前浏览器识别。确认加入后仍需单独授权应用。</p>
      {!manager && <p>如果这是你常用的手机，勾选下方选项后，就能用它扫描其他设备的确认二维码。</p>}
      {!manager && <label className="check-line"><input type="checkbox" checked={allow} onChange={e=>setAllow(e.target.checked)}/>允许这台设备确认以后的加入申请</label>}
      <details><summary>核对完整设备指纹</summary><code className="pem">{candidate.id}</code></details>
    </>}
  </Modal>
}

function Constellation(){
  return <svg className="p-art" aria-hidden="true" viewBox="0 0 336 152" fill="none">
    <defs><pattern id="p-grid" width="16" height="16" patternUnits="userSpaceOnUse"><circle cx="4" cy="4" r=".95" fill="var(--sky)" opacity=".23"/></pattern>
      <linearGradient id="p-path"><stop stopColor="var(--teal)"/><stop offset="1" stopColor="var(--sky)"/></linearGradient></defs>
    <rect width="336" height="152" fill="url(#p-grid)"/>
    <g stroke="var(--sky)" opacity=".19"><circle cx="178" cy="76" r="67"/><circle cx="178" cy="76" r="47"/></g>
    <path className="dashes" stroke="url(#p-path)" strokeWidth="1.6" strokeDasharray="6 6" d="M53 43h42Q110 43 119 55T149 76h59q13 0 21-14t25-14h34M86 122h24q15 0 26-17l20-21m46 0 15 16q14 15 29 15h19"/>
    {[[53,43],[288,48],[86,122],[266,115]].map(([x,y],i)=><g key={x} transform={'translate('+x+' '+y+')'}>
      <circle r="13" fill="var(--surface)" stroke={i%2?'var(--sky)':'var(--teal)'} opacity=".9"/>
      <circle r="4.2" fill={i%2?'var(--sky)':'var(--teal)'}/></g>)}
    <circle cx="178" cy="76" r="33" fill="var(--surface)" stroke="url(#p-path)" strokeWidth="1.5"/>
    <ShieldCheck color="var(--teal)" strokeWidth={1.6} x="161" y="59" width="34" height="34"/>
  </svg>
}

export function Personal({data,view,advanced,light,theme}: {
  data:Center; view:PersonalView;advanced:()=>void;light:boolean;theme:()=>void
}) {
  const {logout,error,refresh,syncing,toast}=useCenter()
  const [dialog,setDialog]=useState<Dialog>(null)
  const [showStopped,show]=useState(false)
  useEffect(()=>{document.title='我的设备 · '+data.title},[data.title])
  const close=()=>setDialog(null)
  const add=()=>setDialog('add')
  const account=()=>setDialog('account')
  const online=(id:string)=>data.network.online.includes(id)
  const find=(id:string)=>data.devices.find(d=>d.id===id)
  const name=(id:string)=>find(id)?.name||short(id)
  const devices=data.devices.filter(d=>view.members.includes(d.id))
  const restoring=data.devices.filter(d=>view.restoring?.includes(d.id)&&d.state==='pending')
  const legacy=data.devices.filter(d=>d.state==='approved'&&!view.members.includes(d.id))
  const shares=view.reports.flatMap(report=>report.items.map(item=>({report,item,
    task:view.stops.find(s=>s.device===report.id && s.mapping===item.id)})))
  const active=shares.filter(({item})=>item.enabled&&(!item.expires||item.expires>data.now))
  const pending=view.requests.filter(r=>r.expires>data.now)
  const connected=devices.filter(d=>online(d.id)).length
  const stale=(r:Report)=>!r.at||!online(r.id)||r.at<data.now-180
  const missing=view.reports.filter(r=>!r.at || r.members.some(id=>find(id)?.state==='revoked'))
  const stop=(share:Share,device:string)=>setDialog({stop:share,device})
  const save=(path:string,values:unknown,msg:string)=>async()=>{await change(path,values,msg);close()}
  const detail=typeof dialog==='object'&&dialog&&'detail' in dialog?dialog.detail:null
  const moving=dialog&&typeof dialog==='object'&&'transfer' in dialog?dialog:null
  const snapshot=view.reports.find(r=>r.id===detail?.id)
  return <div className="personal">
    <div className="p-bar"><div className="p-width">
      <Brand title={data.title}/>
      <div className="p-tools">
        <button className="switch-view" onClick={advanced} aria-label="高级模式"><Settings2 size={16}/><span>高级模式</span></button>
        <button className="icon" aria-label="刷新数据" title="刷新数据" onClick={refresh} disabled={syncing}><RefreshCw size={16} className={syncing?'spin':''}/></button>
        <button className="icon" aria-label="切换主题" onClick={theme}>{light?<Moon size={17}/>:<Sun size={18}/>}</button>
        <button className="icon" aria-label="退出登录" title="退出登录" onClick={logout}><LogOut size={17}/></button>
      </div>
    </div></div>
    <main className="p-width p-body">
      <Notice text={error}/>
      <div className="p-head"><div><div className="p-label"><StatusDot status={data.network.ready&&!error?'online':'away'} size="sm"
        label={error?'同步中断':data.network.ready?'中心在线':'中心启动中'}/><span>个人网络</span></div>
        <h1>我的设备</h1>
        <p>{devices.length? connected+' / '+devices.length+' 台设备在线，'+active.length+' 项共享已开启。':'在你的电脑和手机之间安全地访问应用与文件。'}</p></div>
        <div className="p-cta"><Button variant="secondary" onClick={account}><UserRound size={16}/>{view.account || '设备账号'}</Button>
          <Button onClick={view.enabled?add:account}><Plus size={17}/>添加设备</Button></div></div>
      {!view.enabled && !!view.account && <div className="p-advice"><CirclePause size={18}/>新设备登录已暂停。已有设备不受影响。<button onClick={account}>重新设置密码</button></div>}
      {restoring.length>0&&<section className="p-wait"><h2>从备份恢复 <span>{restoring.length}</span></h2>
        <p>这些设备仍在等待你重新核对。原来的设备密码和管理权限没有恢复。</p>
        {restoring.map(d=><div key={d.id} className="p-line">
          <div className="p-ident"><ShieldCheck/><div><b>{d.name}</b><small>{short(d.id)}</small></div></div>
          <div className="p-cta"><Button variant="secondary" size="sm" onClick={()=>setDialog({restore:d,deny:true})}>拒绝</Button>
          <Button size="sm" onClick={()=>setDialog({restore:d})}>核对指纹</Button></div>
        </div>)}</section>}
      {pending.length>0&&<section className="p-wait"><h2>等待确认 <span>{pending.length}</span></h2>
        {pending.map(r=><div key={r.id} className="p-line">
          <div className="p-ident"><Smartphone/><div><b>{r.name}</b><small>请核对确认码 · {Math.max(1,Math.ceil((r.expires-data.now)/60))} 分钟后过期</small></div></div>
          <div className="p-cta"><Button variant="secondary" size="sm" onClick={()=>setDialog({review:r,deny:true})}><X size={14}/>拒绝</Button>
          <Button size="sm" onClick={()=>setDialog({review:r})}><Check size={15}/>确认设备</Button></div>
        </div>)}</section>}
      {!devices.length&&!pending.length&&!restoring.length ? <section className="p-onboard">
        <div><h2>{view.enabled?'连接第一台设备':'先设置一个设备账号'}</h2>
          <p>{view.enabled?'在家中电脑登录设备账号，然后回到这里核对确认码。':'电脑和手机共用这个账号。每台新设备都需要你确认，管理员密码留在后台。'}</p>
          <Button onClick={view.enabled?add:account}>{view.enabled?'查看连接方式':'设置设备账号'}<ArrowRight size={16}/></Button>
        </div><Constellation/>
      </section> : <div className="p-cards">
        {devices.map(device=>{
          const Icon=icon(device.name)
          const current=view.reports.find(r=>r.id===device.id)
          const count=active.filter(s=>s.report.id===device.id).length
          const managing=device.id===view.manager
          return <button className="p-card" key={device.id} onClick={()=>setDialog({detail:device})}>
            <div className="p-spread"><span className="p-device"><Icon size={22}/></span><StatusDot size="sm" status={online(device.id)?'online':'offline'} label={online(device.id)?'在线':'离线'}/></div>
            <h2>{device.name}</h2>
            <div className="p-meta">{managing&&<span><Crown size={13}/>管理设备</span>}
              <span>{!current?.at?'等待首次同步':(stale(current)?'上次同步 · ':'')+count+' 项共享'}</span><ChevronRight size={16}/></div>
          </button>
        })}
      </div>}
      {missing.length>0&&<div className="p-advice"><Clock3 size={16}/>等待 {missing.map(r=>name(r.id)).join('、')} 同步设备名单。离线设备可能仍在使用到期前的许可。</div>}
      <section className="p-section">
        <div className="p-sectionhead"><h2>共享与访问</h2><button onClick={()=>show(!show)}>{showStopped?'只看已开启':'显示全部'}<ChevronRight size={14}/></button></div>
        <div className="p-list">
        {(showStopped?shares:active).map(({item,report,task})=>{
          const Icon=item.kind==='stream'?Gamepad2:item.kind==='desktop'?Monitor:Network
          return <div key={report.id+item.id} className="p-share">
            <div className="p-ident"><Icon/><div><b>{item.name}</b><small>{name(report.id)} · {kinds[item.kind]}</small></div></div>
            <div className="p-scope"><small>允许访问</small><span>{item.allow.map(name).join('、')||'未授权设备'}</span>
              {item.offline.map(o=><small key={o.peer} className="p-until"><Clock3 size={13}/>{name(o.peer)} · {o.until>data.now?'可离线至 '+when(o.until):'离线许可未生效'}</small>)}</div>
            <div className="p-scope"><span className={task||stale(report)?'p-slow':'p-ok'}>{task?'等待设备停止':stale(report)?'上次回报':item.enabled&&(!item.expires||item.expires>data.now)?'已开启':'已停止'}</span><small>{when(report.at)}</small></div>
            <Button variant="secondary" size="sm" disabled={!item.enabled||!!task} onClick={()=>stop(item,report.id)}>{task?'待确认':'停止共享'}</Button>
          </div>})}
          {!(showStopped?shares:active).length&&<div className="p-empty"><Network size={25}/><div><b>当前没有{showStopped?'':'已开启的'}共享</b>
            <p>在家里的电脑打开「共享此设备」，选择应用和可访问的设备。授权后，这里会列出访问范围和离线期限。</p></div></div>}
        </div>
      </section>
      {legacy.length>0&&<button className="p-old" onClick={()=>setDialog('existing')}><Server size={17}/>迁入已登记的设备（{legacy.length} 台）<ChevronRight size={15}/></button>}
      <p className="p-foot"><Shield size={14}/>共享状态由设备回报。中心无法查看传输内容，也不能替设备开启共享。</p>
    </main>
    {dialog==='existing'&&<Modal title="已登记的设备" close={close}>
      <p>将自己的旧设备迁入个人网络。设备身份、现有映射和授权会保留。来宾设备请留在高级模式。</p>
      {!view.enabled&&<Button type="button" onClick={account}>先启用设备账号</Button>}
      {legacy.map(d=><div key={d.id} className="p-line"><div className="p-ident"><Laptop/><div><b>{d.name}</b><small>{short(d.id)}</small></div></div>
        <Button type="button" size="sm" variant="secondary" disabled={!view.enabled} onClick={()=>setDialog({transfer:d})}>选择设备</Button></div>)}
      <Button type="button" variant="secondary" onClick={advanced}>前往高级模式管理</Button>
    </Modal>}
    {moving&&<Modal title="迁入个人网络" close={close} submit="生成迁入码"
      action={moving.ticket || view.members.includes(moving.transfer.id) ? undefined : async()=>{
        const ticket=await change<{code:string;expires:number}>('personal/transfer',{id:moving.transfer.id},'迁入码已生成')
        setDialog({...moving,ticket})
      }}>
      <b>{moving.transfer.name}</b>
      {view.members.includes(moving.transfer.id)?<p>已迁入个人网络。原有共享和密钥保持不变。</p>:moving.ticket?
        moving.ticket.expires>data.now?<><p>用这台设备扫码，或打开「设置 → 迁入个人网络」输入下方数字。仅本设备可用，有效至 {when(moving.ticket.expires)}。</p>
          <code className="p-digits">{moving.ticket.code.slice(0,4)} {moving.ticket.code.slice(4)}</code>
          <ScanCode title="迁入个人网络" value={`awatransfer1.${data.fingerprint}.${moving.transfer.id}.${moving.ticket.code}`}
            now={data.now} expires={moving.ticket.expires} hint="仅在所选设备上扫描，核对身份后确认迁入。"/>
          <p>如果设备上没有这个选项，请先升级设备服务和客户端。</p></>:<p>迁入码已过期，请重新选择设备。</p>
        :<><p>在设备的「本机身份」中核对完整公钥指纹。确认后，此设备将自动信任其他已确认成员并向中心同步共享摘要。不会自动开放新服务。</p>
          <code className="pem">{moving.transfer.id}</code>
          <label><input type="checkbox" required/> 已核对指纹，确认是我的设备</label></>}
    </Modal>}
    {dialog==='account'&&<AccountDialog data={data} view={view} close={close} add={add} lock={()=>setDialog('lock')}/>}
    {dialog==='lock'&&<Modal close={close} title="暂停新设备登录" submit="暂停登录" danger
      action={save('personal/account',{account:view.account,password:'',enabled:false},'已暂停新设备登录')}>
      <p>待确认的申请将被清除。已有设备继续工作。重新开放登录时，需要设置新密码。</p></Modal>}
    {dialog==='add'&&<DeviceSetup view={view} close={close}/>}
    {dialog&&typeof dialog==='object'&&'review' in dialog&&(
      pending.some(r=>r.id===dialog.review.id&&r.expires===dialog.review.expires)?
        <ReviewDialog key={dialog.review.id} center={data.fingerprint} candidate={dialog.review} close={close} manager={!!view.manager} deny={!!dialog.deny}/>:
        <Modal title="申请已结束" close={close}><p>申请已处理或过期，请核对最新设备列表。</p></Modal>)}
    {dialog&&typeof dialog==='object'&&'restore' in dialog&&<Modal title={dialog.deny?'拒绝恢复设备':'核对原设备身份'} close={close}
      danger={dialog.deny} submit={dialog.deny?'确认拒绝':'指纹一致，恢复访问'}
      action={save('devices/state',{id:dialog.restore.id,state:dialog.deny?'denied':'approved'},dialog.deny?'已拒绝恢复':'设备已重新确认')}>
      <p>{dialog.deny?'这台设备的密钥将不能再次使用。':'在「'+dialog.restore.name+'」上打开「本机身份」，逐位对照下方设备指纹。请勿恢复曾经丢失或撤销的设备。'}</p>
      <code className="pem">{dialog.restore.id}</code>
      {!dialog.deny&&<label><input type="checkbox" required/> 已核对完整指纹，确认该设备仍由我控制</label>}
    </Modal>}
    {detail&&<Modal title="设备详情" close={close}>
      <div className="p-ident"><Monitor/><div><b>{detail.name}</b><small>{online(detail.id)?'在线':'离线'} · {snapshot?.at?'上次同步 '+when(snapshot.at):'等待同步'}</small></div></div>
      <div className="split"><small>设备公钥指纹</small><CopyButton variant="plain" label="复制指纹" iconOnly value={detail.id}/></div><code className="pem">{detail.id}</code>
      {snapshot?.virtualIp&&<div className="split"><small>多设备组网预留 IP</small><code>{snapshot.virtualIp}</code><CopyButton variant="plain" label="复制虚拟 IP" iconOnly value={snapshot.virtualIp}/></div>}
      {view.stops.some(s=>s.device===detail.id)&&<p>仍有共享等待本机停止，重连后会再次下发。</p>}
      <p>{detail.id===view.manager?'这台设备能核对新设备的加入申请。':'此设备无法批准新设备加入。'}</p>
      <Button variant="secondary" type="button" disabled={!view.account} onClick={()=>setDialog({manager:detail})}><Crown size={16}/>{detail.id===view.manager?'移除管理权限':'设为管理设备'}</Button>
      <Button variant="danger" type="button" onClick={()=>setDialog({revoke:detail})}><ShieldOff size={15}/>撤销设备访问</Button>
    </Modal>}
    {dialog&&typeof dialog==='object'&&'manager' in dialog&&<Modal title="变更管理设备" close={close} submit="确认变更"
      action={save('personal/manager',{id:dialog.manager.id===view.manager?'':dialog.manager.id},'已更新管理设备')}>
      <p>{dialog.manager.id===view.manager?'移除管理权限后，只有中心后台能批准新设备。':
        '允许 '+dialog.manager.name+' 确认新设备的加入申请。原管理设备将失去该权限。'}</p>
    </Modal>}
    {dialog&&typeof dialog==='object'&&'revoke' in dialog&&<Modal title="撤销设备访问" close={close} danger submit="确认撤销"
      action={save('devices/state',{id:dialog.revoke.id,state:'revoked'},'中心已撤销，等待设备同步')}>
      <p>确认撤销「{dialog.revoke.name}」？这台设备的密钥将永久失效，重新加入需要新的设备身份。</p>
      <p>仍与中心断开的共享端可能继续接受未过期的离线许可。重新联网后会同步撤销。</p>
      {active.flatMap(({report,item})=>item.offline.filter(o=>o.peer===dialog.revoke.id&&o.until>data.now)
        .map(o=><small key={report.id+item.id}>{name(report.id)} · {item.name} · 最晚至 {when(o.until)}</small>))}
    </Modal>}
    {dialog&&typeof dialog==='object'&&'stop' in dialog&&<Modal title="停止共享" submit="发送停止请求" danger close={close}
      action={save('personal/stop',{device:dialog.device,mapping:dialog.stop.id},'停止请求已发送')}>
      <p>「{name(dialog.device)}」收到请求后将关闭「{dialog.stop.name}」，并断开使用该共享的连接。设备离线时要等它重新上线。</p>
    </Modal>}
    {toast&&<div className="toast" role="status"><Check size={17}/>{toast}</div>}
  </div>
}
