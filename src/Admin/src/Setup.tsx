import { useEffect, useId, useRef, useState } from 'react'
import type { FormEvent, ReactNode } from 'react'
import {
  ArrowLeft, ArrowRight, Check, CircleCheck, Database, Eye, EyeOff, HardDrive,
  KeyRound, LockKeyhole, PanelsTopLeft, ShieldCheck, UserRoundCog,
} from 'lucide-react'
import { driverNames, request, updateOwner } from './model'
import type { Center, Driver, Site } from './model'
import { Brand, Button, Modal, Notice } from './ui'

type OwnerDraft = { account: string; password: string; repeat: string }
type DatabaseDraft = {
  driver: Driver; host: string; port: number; database: string; user: string; password: string; tls: boolean
}

const defaults = (driver: Driver): DatabaseDraft => ({
  driver, host: '127.0.0.1', port: driver === 'postgresql' ? 5432 : 3306,
  database: 'awaconnect', user: '', password: '', tls: true,
})
const emptyOwner: OwnerDraft = {account: '',password: '',repeat: ''}
const steps = [
  {title: '站点设置', icon: PanelsTopLeft, heading: '初始化中心', hint: '为中心命名，设置设备连接时使用的地址。'},
  {title: '数据源', icon: Database, heading: '选择数据源', hint: '设备、邀请、管理账号与审计记录将保存在这里。'},
  {title: '超级管理员', icon: UserRoundCog, heading: '创建超级管理员', hint: '使用这个账号登录中心，管理设备和网络服务。'},
]

export function PasswordField({label, value, set, current = false, optional = false, storage = false}: {
  label: string; value: string; set: (v:string) => void; current?: boolean; optional?: boolean; storage?: boolean
}) {
  const [visible,show] = useState(false)
  const id = useId()
  return <div className="field">
    <label htmlFor={id}>{label}</label>
    <div className="secret">
      <input id={id} type={visible ? 'text' : 'password'} value={value} autoComplete={storage ? 'off' : current ? 'current-password' : 'new-password'}
        required={!optional} spellCheck={false} maxLength={storage ? 512 : 256} autoCapitalize="none"
        placeholder={optional ? '留空保留原密码' : '输入' + label} onChange={e => set(e.target.value)}/>
      <button type="button" className="reveal" aria-label={visible ? '隐藏' + label : '显示' + label}
        aria-pressed={visible} onClick={() => show(!visible)}>{visible ? <EyeOff size={17}/> : <Eye size={17}/>}</button>
    </div>
  </div>
}

export function validateOwner(owner: OwnerDraft, optional: boolean) {
  if (!/^[a-zA-Z0-9][a-zA-Z0-9._-]{2,47}$/.test(owner.account))
    throw Error('账号须由 3 至 48 位字母、数字、点、下划线或短横线组成，以字母或数字开头。')
  const length = [...owner.password].length
  if ((!optional || length) && (!owner.password.trim() || length < 15 || length > 128))
    throw Error('请使用 15 至 128 个字符的密码，建议使用密码管理器生成。')
  if (owner.password !== owner.repeat) throw Error('两次输入的密码不一致。')
}

function OwnerFields({value, set, optional = false}: {
  value: OwnerDraft; set: (value: OwnerDraft) => void; optional?: boolean
}) {
  return <>
    <label>管理员账号<input required value={value.account} maxLength={48} placeholder="例如 admin" autoComplete="username" autoCapitalize="none"
      spellCheck={false} onChange={e=>set({...value, account:e.target.value})}/></label>
    <div className="field">
      <PasswordField label={optional ? '新密码' : '登录密码'} value={value.password} set={password => set({...value,password})} optional={optional}/>
      <small>15 至 128 个字符，可使用长短语或密码管理器。</small>
    </div>
    <PasswordField label="确认密码" value={value.repeat} set={repeat => set({...value,repeat})} optional={optional && !value.password}/>
  </>
}

function Title({value,set}: {value:string; set:(v:string)=>void}) {
  return <label>站点标题<input value={value} maxLength={48} required placeholder="例如 星河家庭网络"
    autoComplete="off" onChange={e=>set(e.target.value)}/></label>
}

export function OwnerDialog({data, close}: {data: Center; close: () => void}) {
  const [title,setTitle] = useState(data.title)
  const [owner,setOwner] = useState({...emptyOwner,account:data.account})
  const [useCode,setUseCode] = useState(false)
  const [proof,setProof] = useState('')
  const existing = !!data.account
  return <Modal title="站点与超级管理员" close={close} submit="保存并重新登录" action={async () => {
    if (!title.trim()) throw Error('请输入站点标题。')
    validateOwner(owner, existing)
    await updateOwner({title:title.trim(), account:owner.account,password:owner.password,proof:useCode ? proof.trim().toLowerCase() : proof,useCode})
  }}>
    <Title value={title} set={setTitle}/>
    <OwnerFields value={owner} set={setOwner} optional={existing}/>
    {existing && <div className="field">
      {useCode ? <label>一次性登录码<input type="password" required autoComplete="one-time-code" placeholder="重新执行 admin-code 获取新码"
        value={proof} onChange={e=>setProof(e.target.value)}/></label> :
        <PasswordField label="当前密码" value={proof} set={setProof} current/>}
      <button className="more alternate" type="button" onClick={()=>{setUseCode(!useCode);setProof('')}}>
        {useCode ? '使用当前密码验证' : '使用本机一次性登录码验证'}</button>
    </div>}
    <p>保存将使现有会话和未使用的登录码失效。</p>
  </Modal>
}

function DatabaseFields({value,set}: {value:DatabaseDraft; set:(v: DatabaseDraft)=>void}) {
  const patch = (values:Partial<DatabaseDraft>) => set({...value,...values})
  const local = (host:string) => host === '127.0.0.1' || host === '::1'
  return <>
    <div className="db-choices" role="group" aria-label="数据源类型">
      {(Object.keys(driverNames) as Driver[]).map(driver => <button type="button" key={driver}
        aria-pressed={driver === value.driver} onClick={()=>{if (value.driver !== driver) set(defaults(driver))}}>
        {driver === 'sqlite' ? <HardDrive size={19}/> : <Database size={19}/>}
        {driverNames[driver]}<i>{driver === value.driver && <Check size={12}/>}</i>
      </button>)}
    </div>
    {value.driver === 'sqlite' ? <div className="db-explain">
      <span className="chip teal"><HardDrive size={19}/></span>
      <div><b>本地文件存储</b><p>适合个人使用，无需安装数据库。中心会在私有数据目录创建 <code>registry.sqlite</code>，备份时请同时保留中心身份。</p></div>
    </div> : <>
      <div className="field-grid host-fields">
        <label>数据库主机<input required placeholder="主机名或 IP" maxLength={253} value={value.host} spellCheck={false}
          onChange={e=>patch({host:e.target.value,tls:!local(e.target.value) || value.tls})}/></label>
        <label>端口<input required type="number" min={1} max={65535} value={value.port || ''} onChange={e=>patch({port:Number(e.target.value)})}/></label>
      </div>
      <div className="field-grid">
        <label>数据库名<input maxLength={63} pattern="[A-Za-z0-9_\-]+" required spellCheck={false} autoComplete="off"
          value={value.database} onChange={e=>patch({database:e.target.value})}/></label>
        <label>数据库用户<input maxLength={128} required autoComplete="off" spellCheck={false} value={value.user}
          onChange={e=>patch({user:e.target.value})}/></label>
      </div>
      <PasswordField label="数据库密码" value={value.password} set={password=>patch({password})} storage/>
      <label className="check-line"><input type="checkbox" checked={value.tls} disabled={!local(value.host)}
        onChange={e=>patch({tls:e.target.checked})}/>校验 TLS 证书与主机名</label>
      <small>使用专用空库和有建表权限的账号。仅回环地址允许关闭 TLS。连接信息将写入服务器私有文件。</small>
    </>}
  </>
}

export function Setup({ready,artwork,site}: {ready: (info:Site)=>void; artwork: ReactNode; site:Site}) {
  const [step,go] = useState(0)
  const [advanced,customize] = useState(false)
  const [createDevice,enableDevice] = useState(false)
  const [device,setDevice] = useState(emptyOwner)
  const [title,setTitle] = useState('AwaConnect')
  const [endpoint,setEndpoint] = useState('https://127.0.0.1:7443')
  const [listen,setListen] = useState('127.0.0.1')
  const [stun,setStun] = useState('7443')
  const [relay,setRelay] = useState(true)
  const defaultQuic = site.quicOverride ?? (site.quicSupported ? 7444 : 0)
  const [quic,setQuic] = useState(defaultQuic !== 0)
  const [quicPort,setQuicPort] = useState(String(defaultQuic || 7444))
  const port = relay && quic ? Number(quicPort) : 0
  const [db,setDb] = useState(defaults('sqlite'))
  const [owner,setOwner] = useState(emptyOwner)
  const [error,setError] = useState('')
  const [busy,setBusy] = useState(false)
  const [starting,setStarting] = useState(false)
  const heading = useRef<HTMLHeadingElement>(null)
  const current = steps[step]
  const visibleSteps=advanced?steps:[steps[0],steps[2]]
  useEffect(() => {heading.current?.focus({preventScroll:true}); window.scrollTo(0,0)}, [step])
  const changeStep = (i:number) => {setError('');go(i)}

  async function submit(e:FormEvent) {
    e.preventDefault()
    if (busy || starting) return
    setBusy(true); setError('')
    try {
      if (step === 0) {
        if (!title.trim()) throw Error('请输入站点标题。')
        if (!/^https:\/\/[^/?#@\s]+\/?$/i.test(endpoint.trim()) || !listen.trim() || !stun)
          throw Error('请核对中心 HTTPS 地址、监听 IP 和 UDP 端口。')
        if (port && (port === Number(stun) || port === site.stunAltPort))
          throw Error('QUIC 中继与 UDP 探测需要使用不同端口。')
        if (!relay && site.quicOverride) throw Error('启动配置已指定 QUIC 端口，请保留中心中继或先调整启动配置。')
        changeStep(advanced?1:2)
      } else if (step === 1) {
        if (db.driver !== 'sqlite') await request('setup/test',{storage:db})
        changeStep(2)
      } else {
        validateOwner(owner,false)
        if(createDevice) {
          validateOwner(device,false)
          if(device.account.toLowerCase()===owner.account.toLowerCase()||device.password===owner.password)
            throw Error('请为设备设置独立的账号和密码。')
        }
        await request('setup/install', {
          title:title.trim(),endpoint:endpoint.trim(),listen:listen.trim(),stunPort:Number(stun),relay,quicPort:port,
          storage:!advanced||db.driver === 'sqlite' ? {driver:'sqlite'} : db, account:owner.account,password:owner.password,
          personal:createDevice ? {account:device.account,password:device.password} : undefined,
        })
        setStarting(true);setOwner(emptyOwner);setDevice(emptyOwner);setDb(defaults('sqlite'))
        for (let i=0; i<40; i++) {
          await new Promise(resolve=>setTimeout(resolve,250))
          const info = await request<Site>('site').catch(()=>null)
          if (info && !info.setup) {ready(info);return}
        }
        setError('设置已保存。请确认中心服务已启动，再重新打开页面。')
      }
    } catch (e) {setError((e as Error).message)}
    finally {setBusy(false)}
  }
  return <main className="entry setup">
    <div className="wizard">
      <div className="wizard-side">
        <Brand/>
        <ol>{visibleSteps.map(({title,icon:Icon},i) =>
          <li key={title} data-past={i < visibleSteps.indexOf(current)} aria-current={i===visibleSteps.indexOf(current) ? 'step' : undefined}>
            <span>{i<step ? <Check size={18}/> : <Icon size={18}/>}</span><div><small>0{i+1}</small><b>{title}</b></div>
          </li>)}</ol>
        <div className="wizard-art">{artwork}</div>
        <div className="private"><ShieldCheck size={16}/>私有网络 · 自托管中心</div>
      </div>
      <section className="wizard-form" aria-labelledby="heading">
        <div className="step-kicker"><i/>中心安装向导<span>0{visibleSteps.indexOf(current)+1} / 0{visibleSteps.length}</span></div>
        <h1 id="heading" tabIndex={-1} ref={heading}>{starting ? '正在启动中心' : current.heading}</h1>
        <p>{starting ? '设置已保存，正在准备登录页。' : current.hint}</p>
        <Notice text={error}/>
        {starting ? <div className="inline">{error ? <Button onClick={()=>location.reload()}>重新连接</Button> :
          <CircleCheck size={32} className="teal-text"/>}</div> :
        <form onSubmit={submit} autoComplete="off">
          <fieldset key={step} disabled={busy} className="wizard-fields">
            {step === 0 ? <>
              <Title value={title} set={setTitle}/>
              <label>设备连接地址<input type="url" required value={endpoint} maxLength={290} onChange={e=>setEndpoint(e.target.value)} spellCheck={false}/></label>
              <label className="check-line"><input type="checkbox" checked={advanced} onChange={e=>{
                customize(e.target.checked)
                if(!e.target.checked){setRelay(true);setStun('7443');setListen('127.0.0.1');setQuic(defaultQuic!==0);setQuicPort(String(defaultQuic||7444))}
              }}/>自定义监听地址、中继与数据库</label>
              {!advanced&&<>
                <label className="check-line"><input type="checkbox" checked={listen==='0.0.0.0'} onChange={e=>setListen(e.target.checked?'0.0.0.0':'127.0.0.1')}/>允许其他设备连接中心</label>
                <small>使用本机 SQLite。{listen==='0.0.0.0'?'设备端口将在所有 IPv4 网卡监听。上方请填写设备可达的地址。':'默认仅本机访问。'}{port > 0 && <>QUIC 中继使用 UDP {port}。</>}管理后台仍然只在本机监听。</small>
              </>}
              {advanced&&<><div className="field-grid">
                <label>监听 IP<input required value={listen} maxLength={45} onChange={e=>setListen(e.target.value)} spellCheck={false}/></label>
                <label>UDP 探测端口<input type="number" required min={0} max={65535} value={stun} onChange={e=>setStun(e.target.value)}/></label>
              </div>
              <small>默认仅本机可用。跨设备请填可达的 HTTPS 地址和网卡 IP。填 0 关闭 UDP 探测。启用外部监听后，请在服务器执行 awaconnect-server firewall status 检查防火墙。</small>
              <label className="check-line"><input type="checkbox" checked={relay} onChange={e=>setRelay(e.target.checked)}/>允许设备在直连失败时使用中心中继</label>
              {relay && site.quicSupported && <>
                <label className="check-line"><input type="checkbox" checked={quic} disabled={site.quicOverride!=null} onChange={e=>setQuic(e.target.checked)}/>开启 QUIC 中继</label>
                {quic && <label>QUIC 中继端口（UDP）<input type="number" min={1024} max={65535} required value={quicPort} disabled={site.quicOverride!=null} onChange={e=>setQuicPort(e.target.value)}/></label>}
                <small>{site.quicOverride!=null?'由启动配置指定。':''}请避开主、备用 UDP 探测端口。关闭后仍可通过 HTTP/2 等协议中继。</small>
              </>}</>}
            </> : step===1 ? <DatabaseFields value={db} set={setDb}/> : <>
              <div className="install-summary"><LockKeyhole size={15}/><b>{title}</b><span>{driverNames[db.driver]}</span></div>
              <OwnerFields value={owner} set={setOwner}/>
              <label className="check-line"><input type="checkbox" checked={createDevice} onChange={e=>enableDevice(e.target.checked)}/>同时设置个人设备账号</label>
              {createDevice?<><small>客户端使用单独的账号和密码。新设备登录后仍需你确认。</small>
                <label>设备账号<input required autoCapitalize="none" maxLength={48} value={device.account} onChange={e=>setDevice({...device,account:e.target.value})}/></label>
                <PasswordField label="设备密码" value={device.password} set={password=>setDevice({...device,password})}/>
                <PasswordField label="再次输入设备密码" value={device.repeat} set={repeat=>setDevice({...device,repeat})}/></>:<small>也可以稍后在「个人模式」中设置。</small>}
            </>}
          </fieldset>
          <div className="wizard-buttons">
            {step > 0 && <Button type="button" variant="secondary" disabled={busy} onClick={()=>changeStep(advanced?step-1:0)}><ArrowLeft size={16}/>上一步</Button>}
            <Button type="submit" size="lg" loading={busy} disabled={busy}>
              {step===2 ? <><KeyRound size={16}/>完成初始化</> : <>{step===1 && db.driver!=='sqlite' ? '测试连接并继续' : '下一步'}<ArrowRight size={16}/></>}
            </Button>
          </div>
        </form>}
      </section>
    </div>
  </main>
}
