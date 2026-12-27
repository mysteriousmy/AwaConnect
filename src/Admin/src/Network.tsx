import { useState } from 'react'
import { ArrowRight, ChevronLeft, ChevronRight, CircleHelp, Monitor, Network, Router, Unplug } from 'lucide-react'
import { clock, duration, paths, short, size } from './model'
import type { Center, Connection, Device } from './model'
import { Button, Empty, More, PanelHead } from './ui'

type GraphProps = {
  data: Center; open: (device: Device) => void; expand?: () => void; invite?: () => void
}

function pathColor(flow: Connection) {
  if (flow.state === 'draining' || flow.state === 'pairing' || flow.state === 'pending') return 'var(--amber)'
  return flow.relayId ? 'var(--violet)' : 'var(--teal)'
}

export function Topology({data, open, expand, invite}: GraphProps) {
  const [page, setPage] = useState(0)
  const {online, connections} = data.network
  const all = data.devices.filter(d => d.state === 'approved')
    .sort((a, b) => Number(online.includes(b.id)) - Number(online.includes(a.id)))
  const pages = Math.ceil(all.length / 8)
  const at = Math.min(page, Math.max(0, pages - 1))
  const visible = all.slice(at * 8, at * 8 + 8)
  const width = 600, height = 276, cx = width / 2, cy = height / 2
  const points = visible.map((device, i) => {
    const count = Math.ceil((visible.length - i % 2) / 2)
    const y = cy + (Math.floor(i / 2) - (count - 1) / 2) * 65
    return { x: i % 2 ? 488 : 112, y, device, online: online.includes(device.id) }
  })
  const active = new Map<string,Connection>()
  for (const flow of connections) {
    const key = [flow.source, flow.target, Boolean(flow.relayId)].join(':')
    if (!active.has(key)) active.set(key, flow)
  }
  return <section className="panel topology">
    <PanelHead title="网络拓扑">
      {expand ? <More onClick={expand} label="查看详情" expand/> : pages > 1 && <div className="inline pager">
        <button className="icon" aria-label="上一页设备" onClick={() => setPage(at - 1)} disabled={!at}><ChevronLeft/></button>
        {at + 1} / {pages}
        <button className="icon" aria-label="下一页设备" onClick={() => setPage(at + 1)} disabled={at >= pages - 1}><ChevronRight/></button>
      </div>}
    </PanelHead>
    <div className={'map' + (!points.length ? ' no-nodes' : '')}>
      <div className="map-grid"/>
      <svg className="paths" viewBox="0 0 600 276" preserveAspectRatio="none" aria-hidden="true">
        {points.map(p => <path className="link" key={p.device.id} stroke={p.online ? 'var(--sky)' : 'var(--muted)'}
          d={`M${cx} ${cy} C${(cx+p.x)/2} ${cy} ${(cx+p.x)/2} ${p.y} ${p.x} ${p.y}`} opacity={p.online ? .65 : .25}/>)}
        {[...active].map(([id,flow]) => {
          const a = points.find(p => p.device.id === flow.source)
          const b = points.find(p => p.device.id === flow.target)
          if (!a || !b) return null
          const across = a.x !== b.x
          const bend = across ? (a.y + b.y > 276 ? 260 : 12) : (a.x < cx ? 247 : 353)
          const d = flow.relayId
            ? `M${a.x} ${a.y} Q${cx-24} ${a.y} ${cx} ${cy} Q${cx+24} ${b.y} ${b.x} ${b.y}`
            : across ? `M${a.x} ${a.y} C${a.x} ${bend} ${b.x} ${bend} ${b.x} ${b.y}`
              : `M${a.x} ${a.y} C${bend} ${a.y} ${bend} ${b.y} ${b.x} ${b.y}`
          return <path key={id} d={d} className="link live-path" stroke={pathColor(flow)}/>
        })}
      </svg>
      <div className="hub"><div className="hub-inner"><Router size={24}/></div><span>中心</span></div>
      {points.map(p => <button key={p.device.id} onClick={() => open(p.device)} title={p.device.name + ' · ' + short(p.device.id)}
        className={'map-node' + (p.online ? ' up' : '')}
        style={{left: p.x / width * 100 + '%', top: p.y / height * 100 + '%'}}>
        <Monitor size={15}/><b>{p.device.name}</b><i/>
      </button>)}
      {!points.length && <div className="no-peers">
        <strong>{data.devices.some(d => d.state === 'pending') ? '设备正在等待审批' : '还没有已批准的设备'}</strong>
        {invite && <button className="more" onClick={invite}>邀请设备加入 <ArrowRight size={14}/></button>}
      </div>}
    </div>
    <div className="legend">
      <span><i/>控制连接</span><span><i/>直连许可</span><span><i/>中继</span>
      <span>{pages > 1 ? `本页 ${points.length} / 共 ${all.length} 台` : all.length + ' 台设备'}</span>
    </div>
  </section>
}

export function Traffic({data, expand}: { data: Center; expand?: () => void }) {
  const [cursor, setCursor] = useState<number | null>(null)
  const last = data.network.traffic.at(-1)?.at ?? data.now
  const samples = data.network.traffic.filter(s => s.at >= last - 60 && s.at <= last)
  const max = Math.max(1024, ...samples.map(s => s.rate))
  const values = samples.map(s => ({ ...s, x: 396 - 392 * (last - s.at) / 60, y: 130 - 120*s.rate/max }))
  const current = values.at(-1)
  const hover = cursor === null ? null : values.find(p => p.at === cursor)
  const selected = hover || current
  const path = values.map((p,i) => (i ? 'L' : 'M') + p.x + ',' + p.y).join(' ')
  return <section className="panel traffic">
    <PanelHead title="中继流量">{expand ? <More onClick={expand} label="管理" expand/> : <small>最近 60 秒</small>}</PanelHead>
    <div className="rate"><span>{size(selected?.rate ?? 0)}<small>/s</small></span>
      <span>{hover ? clock(hover.at) : '双向合计'}</span></div>
    <div className="graph" onPointerLeave={() => setCursor(null)} onPointerMove={e => {
      const rect = e.currentTarget.getBoundingClientRect()
      const x = 400 * (e.clientX - rect.left) / rect.width
      const closest = values.reduce<typeof current>((prev, p) =>
        !prev || Math.abs(p.x - x) < Math.abs(prev.x - x) ? p : prev, undefined)
      setCursor(closest && Math.abs(closest.x - x) <= 9 ? closest.at : null)
    }}>
      <small>{size(max)}/s</small>
      <svg viewBox="0 0 400 140" preserveAspectRatio="none" role="img" aria-label="最近一分钟的中继转发速率">
        <defs><linearGradient id="fill" x1="0" y1="0" x2="0" y2="1"><stop stopColor="var(--teal)" stopOpacity=".4"/><stop offset="1" stopColor="var(--teal)" stopOpacity=".02"/></linearGradient></defs>
        {[10,50,90,130].map(y => <path key={y} d={`M4 ${y}H396`} stroke="var(--line)" strokeDasharray="3 5"/>)}
        {current && <>
          <path d={path + 'V130H' + values[0].x + 'Z'} fill="url(#fill)"/>
          <path d={path} fill="none" stroke="var(--teal)" strokeWidth="2.4" strokeLinejoin="round" vectorEffect="non-scaling-stroke"/>
        </>}
        {hover && <path d={`M${hover.x} 10V130`} stroke="var(--muted)" strokeDasharray="4 3"/>}
      </svg>
      {selected && <i className="plot-dot" style={{ left: selected.x / 4 + '%', top: selected.y / 1.4 + '%' }}/>}
    </div>
    <div className="ticks"><span>60 秒前</span><span>30 秒前</span><span>现在</span></div>
    <div className="traffic-total">启动后累计转发 <b>{size(data.network.bytes)}</b></div>
  </section>
}

export function Sessions({data, stop}: {data: Center; stop?: (flow: Connection) => void}) {
  const [page,setPage] = useState(0)
  const rows = data.network.connections.filter(item => !stop || item.relayId)
  const at = Math.min(page, Math.max(0, Math.ceil(rows.length / 12) - 1))
  const name = (id: string) => data.devices.find(d => d.id === id)?.name || short(id)
  return <section className="panel">
    <PanelHead title={stop ? '中继会话' : '连接与许可'}><small>{rows.length} 条</small></PanelHead>
    {!rows.length && <Empty><Network size={23}/>{stop ? '当前没有中继会话' : '暂无活跃连接或许可'}</Empty>}
    {rows.length > 0 && <div className="session-list">{rows.slice(at*12,at*12+12).map((f,i) =>
      <div className="session-row" key={f.relayId || i}>
        <span className="path-names"><b title={f.source}>{name(f.source)}</b><ArrowRight size={14}/><b title={f.target}>{name(f.target)}</b></span>
        <span className="proto">{f.protocol.toUpperCase()}</span><span style={{color: pathColor(f)}}>{paths[f.state]}</span>
        <span>{f.relayId ? size(f.bytes) : '—'}</span><span title={clock(f.created)}>{duration(Math.max(0, data.now - f.created))}</span>
        {stop && <Button size="sm" variant="secondary" onClick={() => stop(f)}><Unplug size={14}/>结束</Button>}
      </div>)}</div>}
    {rows.length > 12 && <div className="pager foot">
      <Button size="sm" variant="secondary" disabled={!at} onClick={() => setPage(at-1)}>上一页</Button>
      {at+1} / {Math.ceil(rows.length/12)}
      <Button size="sm" variant="secondary" disabled={(at+1)*12>=rows.length} onClick={() => setPage(at+1)}>下一页</Button>
    </div>}
    <p className="foot"><CircleHelp size={15}/>{stop ? '仅统计已转发的双向密文字节，不含协议开销。' : '中心能确认许可与中继状态。直连是否成功、实际速率和延迟请在客户端查看。'}</p>
  </section>
}
