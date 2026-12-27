import { useState } from 'react'
import { ScanCode, encodeText } from './ScanCode'
import { BadgeCheck, Ban, CircleCheck, Download, FileKey, Fingerprint, Laptop, PencilLine, Search, ShieldAlert, UserPlus } from 'lucide-react'
import { Button, CopyButton, Empty, Modal, More, PanelHead, Pill, SegmentedControl } from './ui'
import { change, deviceStates, download, short, when } from './model'
import type { Center, Device, DeviceState, Invite } from './model'

type ListProps = {
  data: Center; open: (device: Device) => void; invite: () => void
  all?: () => void; cancel?: () => void; pending?: boolean
}

export function Devices({ data, open, invite, all, cancel, pending }: ListProps) {
  const [search,setSearch] = useState('')
  const [filter,setFilter] = useState(pending ? 'pending' : 'all')
  const [page,setPage] = useState(0)
  const online = (d: Device) => data.network.online.includes(d.id)
  const labels = new Map(data.labels.map(l => [l.id,l]))
  const matches = data.devices.filter(d => {
    const tag = labels.get(d.id)
    if (filter === 'inactive' && (d.state === 'approved' || d.state === 'pending')) return false
    if (filter === 'pending' && d.state !== 'pending') return false
    if (filter === 'approved' && d.state !== 'approved') return false
    if (all && d.state !== 'pending' && d.state !== 'approved') return false
    return [d.name,d.id,tag?.group,tag?.note].some(t => t?.toLowerCase().includes(search.toLowerCase().trim()))
  })
  const rank = (d: Device) => d.state === 'pending' ? 0 : online(d) ? 1 : d.state === 'approved' ? 2 : 3
  matches.sort((a,b) => rank(a) - rank(b) || b.changed - a.changed)
  const at = Math.min(page, Math.max(0, Math.ceil(matches.length / 12) - 1))
  const groups = [...new Set(data.labels.map(l => l.group).filter(Boolean))]
  return <div className="stack">
    {!all && <div className="invites">
      <div className="inline"><span className="chip teal"><FileKey/></span><div><b>有效邀请 · {data.invitations}</b><p>每份邀请只能由一台设备使用，加入后仍需核对指纹。</p></div></div>
      <Button size="sm" variant="secondary" disabled={!data.invitations} onClick={cancel}>全部作废</Button>
    </div>}
    <section className="panel devices">
      {all ? <PanelHead title="设备列表"><More label="全部设备" onClick={all}/></PanelHead> : <div className="filter">
        <SegmentedControl value={filter} onValueChange={v => {setFilter(v);setPage(0)}} label="设备状态" options={[
          {value:'all',label:'全部'},{value:'pending',label:'待审批'},{value:'approved',label:'已批准'},{value:'inactive',label:'已停用'}
        ]}/>
        <label className="search"><Search size={16}/><input type="search" aria-label="搜索设备" value={search}
          list="groups" placeholder="搜索名称、分组、备注或指纹" onChange={e => {setSearch(e.target.value);setPage(0)}}/></label>
        <datalist id="groups">{groups.map(group => <option key={group}>{group}</option>)}</datalist>
      </div>}
      <div className={'device-list' + (all ? ' compact' : '')}>
        {!matches.length && <Empty>
          <Laptop size={24}/>{data.devices.length ? '当前列表中没有匹配的设备' : '还没有设备加入网络'}
          {!data.devices.length && <Button variant="secondary" onClick={invite} size="sm"><UserPlus size={15}/>邀请设备</Button>}
        </Empty>}
        {matches.slice(at*12,at*12 + (all ? 4 : 12)).map(d => <button className="device-row" key={d.id} onClick={() => open(d)}>
          <span className="device-info"><span className={'device-icon' + (online(d) ? ' active' : '')}><Laptop size={18}/></span>
            <span><b>{d.name}</b><code>{short(d.id)}</code></span></span>
          {!all && <span className="note"><b>{labels.get(d.id)?.group || '未分组'}</b><small>{labels.get(d.id)?.note || '暂无备注'}</small></span>}
          <Pill device={d} online={online(d)}/>
          {!all && <span className="changed"><small>上次变更</small>{when(d.changed)}</span>}
          <span className="more">{d.state === 'pending' ? '审批' : '详情'}</span>
        </button>)}
      </div>
      {!all && <div className="foot pager"><span>共 {matches.length} 台设备</span>
        {matches.length > 12 && <>
          <Button variant="secondary" size="sm" disabled={!at} onClick={() => setPage(at-1)}>上一页</Button>
          <span>{at+1} / {Math.ceil(matches.length / 12)}</span>
          <Button variant="secondary" size="sm" disabled={(at+1)*12 >= matches.length} onClick={() => setPage(at+1)}>下一页</Button>
        </>}
      </div>}
    </section>
  </div>
}

export function DeviceDialog({ device, data, close }: { device: Device; data: Center; close: () => void }) {
  const label = data.labels.find(l => l.id === device.id)
  const [group, setGroup] = useState(label?.group || '')
  const [note, setNote] = useState(label?.note || '')
  const [step, setStep] = useState<'detail' | 'edit' | Exclude<DeviceState, 'pending'>>('detail')
  const [checked, setChecked] = useState(false)
  const details = <div className="detail">
    <div className="split"><strong>{device.name}</strong><Pill device={device} online={data.network.online.includes(device.id)}/></div>
    <div className="split"><small><Fingerprint size={15}/> 设备公钥指纹</small><CopyButton label="复制指纹" iconOnly variant="plain" value={device.id}/></div>
    <code className="hash">{device.id}</code>
  </div>
  if (step === 'edit') return <Modal title="分组与备注" close={close} action={async () => {
    await change('devices/label',{ id: device.id, group, note },'设备备注已保存')
    close()
  }}>
    {details}
    <label>分组<input maxLength={32} list="device-groups" placeholder="例如 家庭网络" value={group} onChange={e => setGroup(e.target.value)}/></label>
    <datalist id="device-groups">{[...new Set(data.labels.map(l => l.group).filter(Boolean))].map(group => <option key={group}>{group}</option>)}</datalist>
    <label>备注<input maxLength={120} value={note} onChange={e => setNote(e.target.value)}/></label>
    <p>分组和备注仅管理员可见，不影响设备之间的访问权限。</p>
  </Modal>
  if (step !== 'detail') {
    const approve = step === 'approved'
    const verb = { approved:'批准', revoked:'吊销', denied:'拒绝' }[step]
    return <Modal title={verb + '设备'} close={close} submit={'确认' + verb} danger={!approve} action={async () => {
      if (!checked) throw Error('请先核对指纹并确认。')
      await change('devices/state', {id:device.id,state:step}, device.name + ' ' + deviceStates[step])
      close()
    }}>
      {details}
      <p>{approve ? '请与设备上「本机身份」中的完整指纹逐位核对。批准后，双方还需要互相信任并授权具体服务。' :
        step === 'revoked' ? '吊销不可撤销。中心将停止签发新许可，已断开控制通道的直连可能维持到许可过期。' :
          '拒绝后同一密钥无法再次申请加入，此操作不可撤销。'}</p>
      <label className="check"><input type="checkbox" checked={checked} onChange={e => setChecked(e.target.checked)}/>
        {approve ? '我已核对设备公钥指纹' : '我已核对指纹并了解操作后果'}</label>
    </Modal>
  }
  return <Modal title={device.state === 'pending' ? '审批设备申请' : '设备详情'} close={close}>
    {details}
    <dl className="spec">
      <dt>分组</dt><dd>{label?.group || '未分组'}</dd><dt>备注</dt><dd>{label?.note || '—'}</dd>
      <dt>登记时间</dt><dd>{when(device.created)}</dd><dt>最近变更</dt><dd>{when(device.changed)}</dd>
      <dt>活跃许可与会话</dt><dd>{data.network.connections.filter(f => f.source === device.id || f.target === device.id).length}</dd>
    </dl>
    <div className="inline wrap">
      <Button variant="secondary" onClick={() => setStep('edit')} type="button"><PencilLine size={15}/>分组与备注</Button>
      {device.state === 'pending' && <>
        <Button variant="danger" type="button" onClick={() => setStep('denied')}><Ban size={15}/>拒绝</Button>
        <Button onClick={() => setStep('approved')} type="button"><BadgeCheck size={16}/>批准</Button>
      </>}
      {device.state === 'approved' && <Button variant="danger" type="button" onClick={() => setStep('revoked')}><ShieldAlert size={15}/>吊销设备</Button>}
    </div>
  </Modal>
}

export function InviteDialog({ data, close }: {data: Center; close: () => void}) {
  const [seconds, setSeconds] = useState('600')
  const [ticket,setTicket] = useState<Invite | null>(null)
  if (ticket) return <Modal title="邀请已生成" close={close}>
    <div className="ticket"><CircleCheck/><b>一次性邀请</b><small>{when(ticket.expires)} 前有效</small></div>
    <p>让目标设备在首页扫码，或通过可信渠道传递邀请文件。对方申请后，在「设备管理」中核对指纹并批准。</p>
    <ScanCode title="一次性设备邀请" value={'awainvite1.'+encodeText(JSON.stringify(ticket))}
      now={data.now} expires={ticket.expires} hint="含一次性凭据，请勿公开。扫码后仍需在设备上核对中心指纹。"/>
    <p>关闭此窗口后无法再次查看邀请。请在使用后删除文件和截图。</p>
    <Button type="button" disabled={data.now >= ticket.expires} onClick={() => download('AwaConnect-' + ticket.expires + '.invite',ticket)}>
      <Download size={16}/>{data.now >= ticket.expires ? '邀请已过期' : '下载邀请文件'}
    </Button>
  </Modal>
  return <Modal title="邀请设备" close={close} submit="生成邀请" action={async () =>
    setTicket(await change<Invite>('invitations',{ seconds: Number(seconds) }, '一次性邀请已生成'))}>
    <p>创建用于加入当前中心的一次性邀请。生成后可扫码或下载文件。</p>
    <div className="detail"><small>中心地址</small><code>{data.config.endpoint}</code>
      <small>中心指纹</small><code className="hash">{data.fingerprint}</code></div>
    <div className="field"><span>有效期</span>
      <SegmentedControl label="邀请有效期" value={seconds} onValueChange={setSeconds} fullWidth options={[
        {value:'300', label:'5 分钟'}, {value:'600', label:'10 分钟'}, {value:'1800', label:'30 分钟'}, {value:'3600', label:'1 小时'}
      ]}/>
    </div>
  </Modal>
}
