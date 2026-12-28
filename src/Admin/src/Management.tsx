import { useEffect, useState } from 'react'
import { Activity, BadgeCheck, Cable, CircleHelp, Download, FileKey, KeyRound, RefreshCw, Search, Settings2, ShieldCheck } from 'lucide-react'
import { audit, change, date, driverNames, download, duration, eventNames, size, when } from './model'
import { OwnerDialog } from './Setup'
import type { Center, Event, Limits } from './model'
import { Button, CopyButton, Empty, Modal, More, Notice, PanelHead, StatusDot } from './ui'

function QuicDialog({data, close}: {data: Center; close: () => void}) {
  const [previous] = useState(data.quicPort ?? 0)
  const [enabled,setEnabled] = useState(Boolean(previous || data.config.quicPort))
  const [value,setValue] = useState(String(previous || data.config.quicPort || 7444))
  const unavailable = [data.config.stunPort, data.stunAltPort].filter(Boolean)
  return <Modal title="QUIC 中继" close={close} submit="保存并应用" action={async () => {
    const port = enabled ? Number(value) : 0
    if (enabled && unavailable.includes(port)) throw Error('该端口用于 UDP 探测，请选择其他端口。')
    await change('relay/quic', {port, previous}, enabled ? 'QUIC 中继已监听 UDP ' + port : '已关闭 QUIC 中继')
    close()
  }}>
    <label className="check-line"><input type="checkbox" checked={enabled} onChange={e=>setEnabled(e.target.checked)}/>开启 QUIC 中继</label>
    {enabled && <label>中继端口（UDP）<input type="number" min={1024} max={65535} required value={value} onChange={e=>setValue(e.target.value)}/>
      {unavailable.length > 0 && <small>UDP 探测已占用 {unavailable.join('、')}。</small>}</label>}
    <p>{enabled?'自动模式会优先尝试 QUIC 中继。请在防火墙和云安全组放行此 UDP 端口，容器需发布同号端口。':
      'HTTP/2 等其他中继仍可用。固定为 QUIC 中继的设备需改为自动选择。'}</p>
    {data.config.stunPort>0 && !data.stunAltPort && <p>{enabled?
      '新版设备还会用这个端口对照 IPv4 映射，帮助建立直连。无需额外开端口。':
      '关闭后，IPv4 直连探测只使用主观察端口。'}</p>}
    <p>保存后立即生效。请等现有 QUIC 中继连接结束后再换端口或关闭。旧版设备重新连接中心后获取新设置。</p>
  </Modal>
}

function QuicSetting({data}: {data: Center}) {
  const [editing,edit] = useState(false)
  const reason = !data.config.relay ? '中心中继已关闭' : !data.quicSupported ? '当前构建未内置 Quinn' :
    data.quicFixed ? '由启动参数或 AWA_QUIC_PORT 指定' : null
  const failed = !reason && !data.quicPort && data.config.quicPort
  return <div className="split quic-setting">
    <div><b>QUIC 中继</b><small>{failed ? '无法监听 UDP '+data.config.quicPort+'。请检查端口占用和证书，或换个端口后保存。' :
      reason ?? '自动模式优先使用，UDP 不通时可回退'}</small></div>
    <div className="inline">
      <StatusDot status={data.quicPort?'online':'offline'} label={data.quicPort?'UDP '+data.quicPort:failed?'监听失败':'已关闭'}/>
      {!reason && <Button variant="secondary" size="sm" onClick={()=>edit(true)}>设置端口</Button>}
    </div>
    {editing && <QuicDialog data={data} close={()=>edit(false)}/>}
  </div>
}

export function RelayConfig({data, edit}: {data: Center; edit: () => void}) {
  const cfg = data.config
  const reserved = data.network.connections.filter(f => f.relayId).length
  return <section className="panel">
    <PanelHead title="中继限制">{cfg.relay && <Button variant="secondary" size="sm" onClick={edit}><Settings2 size={15}/>编辑限制</Button>}</PanelHead>
    <div className="inset">
      <div className="split"><StatusDot status={cfg.relay ? 'online' : 'offline'} label={cfg.relay ? '允许回退到中继' : '中继已关闭'}/><small>{reserved} / {cfg.maxRelays} 条</small></div>
      <progress className="quota" max={cfg.maxRelays} value={reserved} aria-label="已占用中继配额"/>
      <QuicSetting data={data}/>
      <dl className="spec">
        <dt>最大并发</dt><dd>{cfg.maxRelays} 条</dd>
        <dt>总带宽上限</dt><dd>{cfg.relayMbps ? cfg.relayMbps + ' Mbps' : '不限速'}</dd>
        <dt>单会话总量</dt><dd>{size(cfg.relayBytes)}</dd>
      </dl>
    </div>
    <p className="foot"><CircleHelp size={15}/>配额由双向数据共用，达到单会话总量后停止该条中继。</p>
  </section>
}

export function LimitsDialog({close, config}: {close: () => void; config: Limits}) {
  const units = [1,1024,1048576,1073741824,1099511627776]
  const [unit,setUnit] = useState([...units].reverse().find(u => config.relayBytes % u === 0) || 1)
  const [amount,setAmount] = useState(String(config.relayBytes/unit))
  const [count,setCount] = useState(String(config.maxRelays))
  const [rate,setRate] = useState(String(config.relayMbps))
  return <Modal title="编辑中继限制" close={close} submit="保存并应用" action={async () => {
    const bytes = Number(amount) * unit
    if (!Number.isSafeInteger(bytes) || bytes < 65536 || bytes > 2**50) throw Error('单会话总量须为 64 KiB 到 1 PiB 之间的整数字节。')
    await change('relay/limits',{ maxRelays: Number(count), relayMbps: Number(rate), relayBytes: bytes },'中继限制已生效')
    close()
  }}>
    <label>最大并发会话数<input value={count} type="number" min={1} max={128} required onChange={e => setCount(e.target.value)}/></label>
    <label>总带宽上限（Mbps）<input value={rate} type="number" min={0} max={100000} required onChange={e => setRate(e.target.value)}/>
      <small>填 0 表示不限速</small></label>
    <div className="field"><label htmlFor="quota">单会话总量</label><div className="inline">
      <input id="quota" type="number" min={65536/unit} max={2**50/unit} step="any" value={amount} required onChange={e => setAmount(e.target.value)}/>
      <select value={unit} aria-label="流量单位" onChange={e => setUnit(Number(e.target.value))}>
        {units.map((u,i) => <option key={u} value={u}>{['B','KiB','MiB','GiB','TiB'][i]}</option>)}
      </select></div></div>
    <p>请在中继空闲时保存。修改会写入中心配置，直连许可不受影响。</p>
  </Modal>
}

function EventIcon({type}: {type: string}) {
  const Icon = type.startsWith('admin') ? KeyRound : type.includes('invite') ? FileKey :
    type.startsWith('relay') || type === 'limits' ? Cable : type === 'approved' ? BadgeCheck : Activity
  return <span className={'event-icon ' + type}><Icon size={15}/></span>
}

export function Events({ data, all }: { data: Center; all?: () => void }) {
  const [rows,setRows] = useState<Event[]>([])
  const [error,setError] = useState('')
  const [search,setSearch] = useState('')
  const [page,setPage] = useState(0)
  const [revision,setRevision] = useState(0)
  const recent = JSON.stringify(data.recent)
  useEffect(() => {
    if (all) return
    let cancelled = false
    audit().then(items => { if (!cancelled) {setRows(items);setError('')} })
      .catch(e => { if (!cancelled) setError(e.message) })
    return () => { cancelled = true }
  },[!all, revision, recent])
  const filtered = all ? data.recent : rows.filter(r =>
    [r.event, eventNames[r.event], r.subject].some(t => t?.includes(search.trim())))
  const at = Math.min(page,Math.max(0, Math.ceil(filtered.length/16)-1))
  return <section className="panel events">
    {all ? <PanelHead title="最近活动"><More onClick={all} label="全部日志"/></PanelHead> :
      <div className="filter">
        <label className="search"><Search size={16}/><input type="search" aria-label="筛选日志" placeholder="搜索事件或指纹前缀" value={search}
          onChange={e => {setSearch(e.target.value);setPage(0)}}/></label>
        <div className="inline">
          <button className="icon" onClick={() => setRevision(revision+1)} aria-label="刷新日志" title="刷新日志"><RefreshCw size={16}/></button>
          <Button variant="secondary" size="sm" disabled={!filtered.length} onClick={() => download('AwaConnect-audit.json',filtered)}><Download size={15}/>导出筛选结果</Button>
        </div>
      </div>}
    <Notice text={error}/>
    <div className="event-list">
      {filtered.slice(at*16,at*16 + (all ? 4 : 16)).map((r,i) =>
        <div key={i} className="event-row">
          <EventIcon type={r.event}/><div><b>{eventNames[r.event] || r.event}</b>
            {r.subject && <code>{r.subject}</code>}</div>
          <time title={when(r.at)}>{all ? (data.now-r.at < 60 ? '刚刚' : duration(data.now-r.at) + '前') : when(r.at)}</time>
        </div>)}
      {!filtered.length && !error && <Empty>暂无匹配的审计事件</Empty>}
    </div>
    {!all && <div className="foot pager">
      <span>最近 7 天 · 最多 4096 条 · 匹配 {filtered.length} 条</span>
      {filtered.length > 16 && <><Button size="sm" variant="secondary" disabled={!at} onClick={() => setPage(at-1)}>上一页</Button>
        {at+1} / {Math.ceil(filtered.length/16)}
        <Button size="sm" variant="secondary" disabled={(at+1)*16 >= filtered.length} onClick={() => setPage(at+1)}>下一页</Button></>}
    </div>}
  </section>
}

function Command({text}: {text: string}) {
  return <div className="cmd"><code>{text}</code><CopyButton iconOnly label="复制命令" variant="plain" value={text}/></div>
}

export function Settings({ data, expires, lock }: {data: Center; expires: number; lock: () => void}) {
  const cfg = data.config
  const [editing,edit] = useState(false)
  const days = Math.floor((data.httpsExpires-data.now)/86400)
  return <div className="stack">
    <div className="two">
      <section className="panel">
        <PanelHead title="实例信息"><span className="version">{data.version}</span></PanelHead>
        <div className="inset">
          <dl className="spec">
            <dt>中心地址</dt><dd>{cfg.endpoint}</dd><dt>监听地址</dt><dd>{cfg.listen}</dd>
            <dt>设备连接 · TCP</dt><dd>{new URL(cfg.endpoint).port || '443'}</dd>
            {data.stunAltPort > 0 && <><dt>备用探测端口</dt><dd>{data.stunAltPort}</dd></>}
            <dt>UDP 探测端口</dt><dd>{cfg.stunPort || '已关闭'}</dd><dt>许可有效期</dt><dd>{cfg.leaseSeconds} 秒</dd>
            <dt>运行时间</dt><dd>{duration(data.network.uptime)}</dd>
          </dl>
          <QuicSetting data={data}/>
          <details className="firewall-help">
            <summary>检查入站防火墙</summary>
            <p>在运行中心的服务器上执行。使用自定义目录时，在每条命令末尾加上 <code>--data 数据目录</code>。仅监听本机时无需放行。</p>
            <Command text="awaconnect-server firewall status"/>
            <p>核对监听端口后，用管理员权限运行下方命令并确认。默认仅允许内网访问。公网部署需明确加上 <code>--public</code>，另行检查云安全组。</p>
            <Command text="awaconnect-server firewall allow"/>
            <p>规则在重启后保留，不包含管理后台。停用时可单独移除本实例的规则。</p>
            <Command text="awaconnect-server firewall remove"/>
          </details>
          <div className="detail">
            <div className="split"><small>中心证书指纹 · SHA-256</small><CopyButton value={data.fingerprint} iconOnly variant="plain" label="复制中心指纹"/></div>
            <code className="hash">{data.fingerprint}</code>
          </div>
        </div>
      </section>
      <section className="panel">
        <PanelHead title="安全与会话"><ShieldCheck size={19} className="teal-text"/></PanelHead>
        <div className="inset">
          <dl className="spec">
            <dt>HTTPS 证书到期</dt><dd>{date(data.httpsExpires)}</dd>
            <dt>剩余有效期</dt><dd className={days < 30 ? 'amber-text' : 'teal-text'}>{days < 0 ? '已过期' : days + ' 天'}</dd>
            <dt>管理地址</dt><dd>{location.origin}</dd><dt>本次登录有效至</dt><dd>{when(expires)}</dd>
          </dl>
          <p>会话仅在当前页有效，刷新需重新登录。忘记密码时，可在服务器用 admin-code 获取一次性登录码。</p>
          <Button variant="secondary" onClick={lock}><KeyRound size={15}/>退出管理后台</Button>
        </div>
      </section>
    </div>
    <section className="panel">
      <PanelHead title="站点与超级管理员">
        <Button size="sm" variant="secondary" onClick={()=>edit(true)}><Settings2 size={15}/>编辑站点</Button>
      </PanelHead>
      <div className="inset site-details">
        <div><small>站点标题</small><b>{data.title}</b></div>
        <div><small>数据源</small><b>{driverNames[data.driver]}</b></div>
        <div><small>超级管理员</small><b>{data.account || '未设置 · 仅登录码'}</b></div>
      </div>
      {editing && <OwnerDialog data={data} close={()=>edit(false)}/>}
    </section>
    <section className="panel">
      <PanelHead title="本机维护" hint="在服务器上以数据目录所有者执行。将示例路径和参数替换为实际值。"/>
      <div className="maintenance">
        <article><b>备份与迁移</b><p>需要本机安装 age。自定义数据目录时请加 --data 路径。单独保管摘要和解密身份。</p>
          <Command text="./awaconnect-server backup --out /path/to/new-backup --recipient AGE_PUBLIC"/>
        </article>
        <article><b>恢复到新实例</b><p>恢复需要空目录。已有邀请失效，设备必须重新核对和审批。</p>
          <Command text="./awaconnect-server restore --data /path/to/empty-dir --from /path/to/new-backup --sha256 DIGEST --identity /path/to/identity"/>
        </article>
        <article><b>更新 HTTPS 证书</b><p>先停止中心，在原目录续期后重启。自定义目录请加 --data 路径。</p>
          <Command text="./awaconnect-server renew-https"/>
        </article>
      </div>
    </section>
  </div>
}
