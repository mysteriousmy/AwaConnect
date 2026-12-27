import { useEffect, useRef, useState } from 'react'
import { QRCodeSVG } from 'qrcode.react'

// Keep every QR operation local, including the first approval from a CLI-only device.
export function encodeText(value: string) {
  const bytes = new TextEncoder().encode(value)
  return btoa(String.fromCharCode(...bytes)).replaceAll('+','-').replaceAll('/','_').replace(/=+$/, '')
}

type Props = { value:string; title:string; hint:string; file?:string; expires?:number; now?:number }
export function ScanCode(props:Props) {
  // An already visible or expired ticket must not expose or hide its replacement.
  return <Ticket key={props.value} {...props}/>
}
function Ticket({value,title,hint,expires,now,file}:Props) {
  const [visible,setVisible] = useState(false)
  const [expired,setExpired] = useState(false)
  const vector = useRef<SVGSVGElement>(null)
  const [failed,setFailed] = useState(false)
  useEffect(()=>{
    if (expires===undefined || now===undefined) return
    const timer=window.setTimeout(()=>setExpired(true),Math.max(0,expires-now)*1000)
    return ()=>window.clearTimeout(timer)
  },[expires,now])
  if(expired || (expires!==undefined && now!==undefined && now>=expires))return null
  if (value.length>2953) return <small>内容超出单张二维码容量，请使用文件。</small>
  async function save(){
    const svg=vector.current
    if(!svg) return
    setFailed(false)
    try {
      // Rasterize only on demand. Keep an integer number of pixels per
      // module, independent of browser zoom, layout width and screen DPI.
      const size=svg.viewBox.baseVal.width*8
      if(!size || size>1600) throw Error()
      const source=svg.cloneNode(true) as SVGSVGElement
      source.setAttribute('width',String(size))
      source.setAttribute('height',String(size))
      const image=new Image()
      image.src='data:image/svg+xml;charset=utf-8,'+encodeURIComponent(new XMLSerializer().serializeToString(source))
      await image.decode()
      if(vector.current!==svg) return
      const canvas=document.createElement('canvas')
      canvas.width=canvas.height=size
      const context=canvas.getContext('2d')
      if(!context) throw Error()
      context.drawImage(image,0,0)
      const link=document.createElement('a')
      link.href=canvas.toDataURL('image/png')
      link.download='AwaConnect-'+(file||title)+'.png'
      link.click()
    } catch { setFailed(true) }
  }
  return <div className="scan-code">
    <div className="mini-controls"><button type="button" aria-expanded={visible} onClick={()=>setVisible(!visible)}>
      {visible?'收起二维码':'显示二维码'}
    </button>{visible&&<button type="button" onClick={save}>保存二维码图片</button>}</div>
    {visible && <div className="qr">
      {failed && <small role="alert">无法生成图片，请直接扫描或保存文件。</small>}
      <QRCodeSVG ref={vector} value={value} size={344} level="L" marginSize={4} title={title}/>
      <small>{hint}</small>
    </div>}
  </div>
}

// Accept only a bounded PNG screenshot. Check IHDR before decoding, then
// verify the decoded dimensions as well. Never upload the picture or code.
export async function approvalImage(file: File, center:string, device:string) {
  const invalid = '请选择新设备的确认二维码 PNG 图片，或手动输入 8 位码。'
  if(file.size<33 || file.size>8*1024*1024) throw Error(invalid)
  const header = new DataView(await file.slice(0,24).arrayBuffer())
  const width=header.getUint32(16), height=header.getUint32(20)
  if(header.getUint32(0)!==0x89504e47 || header.getUint32(4)!==0x0d0a1a0a ||
     header.getUint32(8)!==13 || header.getUint32(12)!==0x49484452 ||
     !width || !height || Math.max(width,height)>8192 || width*height>16777216) throw Error(invalid)
  const image=await createImageBitmap(file).catch(()=>null)
  if(!image) throw Error(invalid)
  try{
    if(image.width!==width || image.height!==height) throw Error(invalid)
    const canvas=document.createElement('canvas')
    const factor=Math.min(1,2048/Math.max(width,height))
    canvas.width=Math.max(1,Math.round(width*factor))
    canvas.height=Math.max(1,Math.round(height*factor))
    const ctx=canvas.getContext('2d')
    if(!ctx) throw Error(invalid)
    ctx.fillStyle='#fff'
    ctx.fillRect(0,0,canvas.width,canvas.height)
    ctx.drawImage(image,0,0,canvas.width,canvas.height)
    const {default:decode}=await import('jsqr')
    const pixels=ctx.getImageData(0,0,canvas.width,canvas.height)
    const qr=decode(pixels.data,pixels.width,pixels.height,{inversionAttempts:'dontInvert'})
    const match=qr?.data.match(/^awaapprove1\.([0-9a-f]{64})\.([0-9a-f]{64})\.([0-9]{8})$/)
    if(!match) throw Error(invalid)
    if(match[1]!==center || match[2]!==device) throw Error('二维码不属于本中心的这台申请设备，请重新核对。')
    return match[3]
  } finally { image.close() }
}
