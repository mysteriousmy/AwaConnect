import { useEffect, useRef, useState } from 'react'
import type { FormEvent, ReactNode } from 'react'
import { AlertCircle, ArrowUpRight, ChevronRight, X } from 'lucide-react'
import { Button } from './components/arc/button/button'
import { CopyButton } from './components/arc/copy-button/copy-button'
import { StatusDot } from './components/arc/status-dot/status-dot'
import SegmentedControl from './components/arc/segmented-control/segmented-control'
import { deviceStates } from './model'
import type { Device } from './model'

export { Button, CopyButton, StatusDot, SegmentedControl }

export function Brand({title = 'AwaConnect'}: {title?: string}) {
  return <div className="brand"><img width="34" height="34" src={new URL('./mark.svg', import.meta.url).href} alt=""/><strong title={title}>{title}</strong></div>
}

export function Pill({ device, online }: { device: Device; online: boolean }) {
  const approved = device.state === 'approved'
  const label = approved ? online ? '在线' : '离线' : deviceStates[device.state]
  const state = approved ? online ? 'online' : 'offline' : device.state === 'pending' ? 'away' : 'busy'
  return <span className={'pill ' + state}><StatusDot aria-hidden="true" status={state} label={label} showLabel={false} pulse={false} size="sm" />{label}</span>
}

export function PanelHead({ title, hint, children }: { title: string; hint?: string; children?: ReactNode }) {
  return <div className="panel-head"><div><h2>{title}</h2>{hint && <p>{hint}</p>}</div>{children}</div>
}
export function More({ onClick, label, expand }: { onClick: () => void; label: string; expand?: boolean }) {
  return <button className="more" onClick={onClick}>{label}{expand ? <ArrowUpRight size={15}/> : <ChevronRight size={15}/>}</button>
}
export function Empty({ children }: {children: ReactNode}) { return <div className="empty">{children}</div> }
export function Notice({ text }: { text: string }) {
  return text && <div className="notice" role="alert"><AlertCircle size={16}/>{text}</div>
}

export function Modal({ title, children, close, action, submit, danger }: {
  title: string; children: ReactNode; close: () => void; action?: () => Promise<void>; submit?: string; danger?: boolean
}) {
  const ref = useRef<HTMLDialogElement>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  useEffect(() => {
    const node = ref.current!
    node.showModal()
    return () => node.close()
  }, [])
  async function save(e: FormEvent) {
    e.preventDefault()
    if (!action || saving) return
    setSaving(true)
    setError('')
    try { await action() }
    catch (err) { setError((err as Error).message) }
    finally { setSaving(false) }
  }
  return <dialog ref={ref} aria-label={title} onCancel={e => { e.preventDefault(); if (!saving) close() }}>
    <form onSubmit={save}>
      <div className="modal-head"><h2>{title}</h2><button aria-label="关闭" type="button" className="icon" onClick={close} disabled={saving}><X size={19}/></button></div>
      <div className="modal-body">{children}<Notice text={error}/></div>
      {action && <div className="modal-actions">
        <Button variant="secondary" type="button" onClick={close} disabled={saving}>取消</Button>
        <Button variant={danger ? 'danger' : 'primary'} type="submit" loading={saving} disabled={saving}>{submit ?? '保存'}</Button>
      </div>}
    </form>
  </dialog>
}
