import { create } from 'zustand'
import type { PersonalView } from './Personal'

export type DeviceState = 'approved' | 'pending' | 'revoked' | 'denied'
export type Device = { id: string; name: string; state: DeviceState; created: number; changed: number }
export type Label = { id: string; group: string; note: string }
export type Event = { at: number; event: string; subject: string }
export type Sample = { at: number; rate: number }
export type Connection = {
  source: string; target: string; protocol: string; state: 'grant' | 'pending' | 'relay' | 'pairing' | 'draining'
  created: number; expires: number; bytes: number; relayId?: string
}
export type Limits = { maxRelays: number; relayMbps: number; relayBytes: number }
export type Driver = 'sqlite' | 'mysql' | 'mariadb' | 'postgresql'
export const driverNames = { sqlite: 'SQLite', mysql: 'MySQL', mariadb: 'MariaDB', postgresql: 'PostgreSQL' }
export type Site = { title: string; setup: boolean; passwordEnabled: boolean
  quicSupported?: boolean; quicOverride?: number; stunAltPort?: number }
export type Credentials = {code: string} | {account: string; password: string}
export type Center = {
  title: string; account: string; driver: Driver
  version: string; now: number; fingerprint: string; httpsExpires: number; invitations: number; quicPort?: number | null
  quicFixed: boolean; quicSupported: boolean; stunAltPort: number
  config: Limits & { endpoint: string; listen: string; relay: boolean; leaseSeconds: number; stunPort: number; quicPort?: number }
  network: { ready: boolean; uptime: number; online: string[]; connections: Connection[]; bytes: number; traffic: Sample[] }
  devices: Device[]; labels: Label[]; recent: Event[]
}
export type Invite = { version: number; endpoint: string; root: string; token: string; expires: number }

const messages: Record<string, string> = {
  invalid_credentials: '账号或密码不正确，请重新输入。',
  invalid_proof: '身份验证未通过，请核对当前密码或重新获取登录码。',
  already_initialized: '中心已经完成初始化，请刷新页面登录。',
  setup_busy: '已有初始化操作在进行，请稍后再试。',
  database_not_empty: '目标数据库已有表，请使用专用的空库。现有数据未更改。',
  database_unavailable: '连接失败，请检查数据库地址、账号权限和 TLS 证书。',
  installation_failed: '初始化未完成。请检查目录、建表权限及数据库状态，勿删除已有数据。',
  invalid_listener: '无法绑定设备端口，请检查本机监听 IP、端口占用和管理端口冲突。',
  invalid_confirmation: '请在新设备上核对 8 位确认码。申请可能已过期或已处理。',
  invalid_code: '登录码无效或已过期，请在中心重新生成。',
  invalid_request: '输入超出允许范围，请检查后再试。',
  invalid_label: '请检查分组与备注，不能含控制字符。',
  relay_ended: '这条中继会话已经结束。',
  relay_busy: '有中继会话正在使用配额，请在中继空闲时保存。',
  relay_disabled: '此实例已关闭中心中继。',
  quic_unsupported: '当前中心未内置 QUIC 中继，请使用 Linux 或 Windows 正式发布包。',
  quic_fixed: '端口由启动参数或 AWA_QUIC_PORT 指定。请在部署配置中修改。',
  quic_changed: '其他管理员已修改中继端口，请刷新后重试。',
  quic_invalid: '请使用 1024 至 65535 的独立 UDP 端口，避开主、备用探测端口。',
  quic_bind: '未能监听新端口。请检查端口占用与实例证书，原设置已保留。',
  quic_busy: '还有设备在使用 QUIC 中继或正在建立中继，请稍后再试。',
  device_changed: '设备状态已变化，请刷新后重新核对。',
}

// The bearer is scoped to this tab's live document. No browser storage, URL,
// cookie or persisted Zustand store ever receives a session or invitation.
let token = ''
let sequence = 0
export async function request<T = void>(path: string, body?: unknown): Promise<T> {
  const current = token
  const headers: Record<string, string> = { 'X-Awa-Admin': '1' }
  if (current) headers.Authorization = 'Bearer ' + current
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  let response: Response
  try {
    response = await fetch('/api/' + path, {
      method: body === undefined ? 'GET' : 'POST', headers, body: JSON.stringify(body),
      cache: 'no-store', credentials: 'omit', redirect: 'error', mode: 'same-origin',
      signal: AbortSignal.timeout(path.startsWith('setup/') ? 45000 : 12000),
    })
  } catch {
    throw Error('无法连接中心，请检查服务和管理通道。')
  }
  if (current !== token) throw Error('管理会话已更改。')
  if (!response.ok) {
    if (response.status === 401 && current) {
      clearSession('会话已失效，请重新登录。')
      throw Error('会话已失效。')
    }
    if (response.status === 429) throw Error('操作过于频繁，请稍后再试。')
    if (response.status === 403) throw Error('管理地址不匹配，请核对地址、协议和端口。')
    const data = await response.json().catch(() => null)
    if (path === 'personal/review' && data?.code === 'invalid_code') throw Error(messages.invalid_confirmation)
    throw Error(messages[data?.code] || (response.status === 400 ? '请核对输入格式。' : '操作未完成，请查看中心状态。'))
  }
  return response.status === 204 ? undefined as T : await response.json()
}

type State = {
  data: Center | null; personal: PersonalView | null; expires: number; updated: number; error: string; toast: string
  busy: boolean; syncing: boolean
  login: (credentials: Credentials) => Promise<void>
  logout: () => Promise<void>
  refresh: () => Promise<void>
  notify: (message: string) => void
}

function clearSession(error = '') {
  token = ''
  sequence++
  useCenter.setState({ data: null, personal: null, expires: 0, updated: 0, error, toast: '', busy: false, syncing: false })
}

let notification: number
export const useCenter = create<State>((set, get) => ({
  data: null, personal: null, expires: 0, updated: 0, error: '', toast: '', busy: false, syncing: false,
  async login(credentials) {
    if (get().busy) return
    set({ busy: true, error: '' })
    try {
      const s = await request<{token: string; expires: number}>('session', credentials)
      token = s.token
      set({ expires: s.expires })
      await get().refresh()
    } catch (e) { set({ error: (e as Error).message }) }
    finally { set({ busy: false }) }
  },
  async logout() {
    if (get().busy) return
    set({ busy: true })
    try { await request('logout', {}); clearSession() }
    catch { clearSession('本页已锁定。若中心断线，请运行 admin-lock 注销服务端会话。') }
  },
  async refresh() {
    if (!token) return
    const id = ++sequence
    set({ syncing: true })
    try {
      const [data,personal] = await Promise.all([request<Center>('state'), request<PersonalView>('personal')])
      if (id === sequence) set({ data,personal, error: '', updated: Date.now() })
    } catch (e) { if (id === sequence) set({ error: (e as Error).message }) }
    finally { if (id === sequence) set({ syncing: false }) }
  },
  notify(message) {
    window.clearTimeout(notification)
    set({ toast: message })
    notification = window.setTimeout(() => set({ toast: '' }), 3200)
  },
}))

export async function updateOwner(values: object) {
  await request('owner', values)
  clearSession()
}
export function expire() { clearSession('本次管理会话已到期，请重新登录。') }
export function audit() { return request<Event[]>('audit') }
export async function change<T = void>(path: string, body: unknown, message: string): Promise<T> {
  const before = token
  const result = await request<T>(path, body)
  if (!before || before !== token) throw Error('会话已失效。')
  useCenter.getState().notify(message)
  void useCenter.getState().refresh()
  return result
}

export const deviceStates = { approved: '已批准', pending: '待审批', revoked: '已吊销', denied: '已拒绝' }
export const paths = { grant: '直连许可', relay: '中继已连接', pending: '协商中', pairing: '中继配对中', draining: '等待到期' }
export const eventNames: Record<string, string> = {
  invite: '生成设备邀请', cancel_invites: '作废未使用的邀请', enroll: '收到设备申请',
  approved: '批准设备', revoked: '吊销设备', denied: '拒绝设备', renew: '设备更新证书',
  restore: '从备份恢复实例', annotate: '更新分组与备注', limits: '修改中继限制',
  relay_stop: '结束中继会话', relay_quic: '调整 QUIC 中继端口', admin_login: '管理员登录', admin_code: '生成一次性登录码',
  personal_join:'收到新设备申请',personal_approved:'已确认设备',personal_denied:'已拒绝新设备',personal_mismatch:'确认码不匹配',
  personal_transfer:'生成旧设备迁入码',personal_transferred:'迁入个人设备',
  personal_manager:'更换管理设备',personal_account:'更新设备账号',personal_lock:'暂停新设备登录',
  stop_requested:'请求停止共享',stop_confirmed:'设备已停止共享',
  owner_change: '更新站点与超级管理员', admin_lock: '锁定管理后台', admin_logout: '管理员退出',
}
export const clock = (s: number) => new Date(s * 1000).toLocaleTimeString('zh-CN', { hour12: false })
export const date = (s: number) => new Date(s * 1000).toLocaleDateString('zh-CN')
export const when = (s: number) => date(s) + ' ' + clock(s)
export const short = (id: string) => id.slice(0, 8) + '…' + id.slice(-4)
export function size(n: number) {
  const i = n ? Math.min(5, Math.max(0, Math.floor(Math.log2(n) / 10))) : 0
  return +(n / (1024 ** i)).toFixed(i ? 1 : 0) + ' ' + ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'][i]
}
export function duration(n: number) {
  if (n < 60) return n + ' 秒'
  if (n < 3600) return Math.floor(n / 60) + ' 分钟'
  if (n < 86400) return Math.floor(n / 3600) + ' 小时 ' + Math.floor(n / 60) % 60 + ' 分钟'
  return Math.floor(n / 86400) + ' 天 ' + Math.floor(n / 3600) % 24 + ' 小时'
}
export function download(name: string, contents: object) {
  const link = document.createElement('a')
  const url = URL.createObjectURL(new Blob([JSON.stringify(contents)], { type: 'application/json' }))
  link.download = name
  link.href = url
  link.click()
  setTimeout(() => URL.revokeObjectURL(url), 5000)
}
