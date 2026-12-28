//! One QR wire format for the desktop, Android and console. A picture is
//! never an authorization. Forward the exact original signed bytes to IPC.
use anyhow::{Context, Result, ensure};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD as B64};
use flate2::{Compression, Decompress, FlushDecompress, Status, write::ZlibEncoder};
use qrcodegen::{QrCode, QrCodeEcc};
use std::{
    io::{Cursor, IsTerminal, Read, Write},
    path::Path,
};
const MAX_CODE: usize = 2953;
const MAX_TEXT: usize = 16384;
const IMAGE_LIMIT: u64 = 8 * 1024 * 1024;

pub fn write_once(path: &Path, data: &[u8]) -> Result<()> {
    let dir = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    ensure!(!path.try_exists()?, "file_exists");
    let mut out = tempfile::NamedTempFile::new_in(dir).context("save_failed")?;
    out.write_all(data).context("save_failed")?;
    out.as_file().sync_all().context("save_failed")?;
    out.persist_noclobber(path).context("save_failed")?;
    Ok(())
}

fn compress(raw: &str) -> Result<String> {
    let bytes = B64.decode(raw)?;
    let mut z = ZlibEncoder::new(Vec::new(), Compression::default());
    z.write_all(&bytes)?;
    Ok(B64.encode(z.finish()?))
}

fn expand(raw: &str, limit: usize) -> Result<String> {
    let compressed = B64.decode(raw)?;
    let mut out = vec![0; limit + 1];
    let mut z = Decompress::new(true);
    let status = z.decompress(&compressed, &mut out, FlushDecompress::Finish)?;
    let n = z.total_out() as usize;
    ensure!(
        status == Status::StreamEnd
            && z.total_in() == compressed.len() as u64
            && (1..=limit).contains(&n),
        "invalid_qr"
    );
    Ok(B64.encode(&out[..n]))
}

fn known(text: &str) -> bool {
    matches!(
        text.split_once('.').map(|(kind, _)| kind),
        Some(
            "awa1"
                | "awa2"
                | "awapair1"
                | "awahelp1"
                | "awacenter1"
                | "awainvite1"
                | "awaverify1"
                | "awalogin1"
                | "awaapprove1"
                | "awatransfer1"
        )
    )
}

pub fn pack(raw: &str) -> Result<String> {
    ensure!(
        raw.len() <= MAX_TEXT && known(raw) && raw.bytes().all(|b| b.is_ascii_graphic()),
        "invalid_qr"
    );
    let data = if let Some(doc) = raw.strip_prefix("awapair1.") {
        let (body, sig) = doc.split_once('.').context("invalid_pair")?;
        ensure!(!sig.is_empty() && sig.len() <= 128, "invalid_pair");
        format!("awaqr1.{}.{sig}", compress(body)?)
    } else if raw.len() > 640 && (raw.starts_with("awa1.") || raw.starts_with("awa2.")) {
        ensure!(raw.len() <= 8192, "invalid_share");
        format!("awashare1.{}.{}", &raw[3..4], compress(&raw[5..])?)
    } else {
        raw.to_owned()
    };
    ensure!(data.len() <= MAX_CODE, "qr_too_large");
    Ok(data)
}

fn unpack(text: &str) -> Result<String> {
    ensure!(!text.is_empty() && text.len() <= MAX_TEXT, "invalid_qr");
    if let Some(doc) = text.strip_prefix("awaqr1.") {
        let (body, sig) = doc.split_once('.').context("invalid_qr")?;
        ensure!(
            text.len() <= MAX_CODE
                && !sig.is_empty()
                && sig.len() <= 128
                && B64.decode(sig).is_ok(),
            "invalid_qr"
        );
        let raw = format!("awapair1.{}.{sig}", expand(body, 12288)?);
        ensure!(raw.len() <= MAX_TEXT, "invalid_qr");
        return Ok(raw);
    }
    if let Some(doc) = text.strip_prefix("awashare1.") {
        let (version, body) = doc.split_once('.').context("invalid_qr")?;
        ensure!(
            text.len() <= MAX_CODE && matches!(version, "1" | "2"),
            "invalid_qr"
        );
        let raw = format!("awa{version}.{}", expand(body, 6144)?);
        ensure!(raw.len() <= 8192, "invalid_qr");
        return Ok(raw);
    }
    Ok(text.to_owned())
}

pub fn read(path: &Path) -> Result<String> {
    let data = if path == Path::new("-") {
        let mut bytes = zeroize::Zeroizing::new(Vec::new());
        std::io::stdin()
            .take(IMAGE_LIMIT + 1)
            .read_to_end(&mut bytes)?;
        ensure!(bytes.len() as u64 <= IMAGE_LIMIT, "file_too_large");
        bytes
    } else {
        crate::store::read_file(path, IMAGE_LIMIT)?
    };
    if data.starts_with(&[0xff, 0xd8, 0xff]) {
        let raw = decode_jpeg(&data).context("invalid_qr")?;
        unpack(&raw).context("invalid_qr")
    } else if data.starts_with(b"\x89PNG\r\n\x1a\n") {
        let raw = decode_png(&data).context("invalid_qr")?;
        ensure!(raw.len() <= MAX_CODE, "invalid_qr");
        unpack(&raw).context("invalid_qr")
    } else {
        ensure!(data.len() <= MAX_TEXT + 2, "file_too_large");
        unpack(std::str::from_utf8(&data).context("invalid_qr")?.trim()).context("invalid_qr")
    }
}

fn dimensions(w: u32, h: u32) -> bool {
    (21..=8192).contains(&w) && (21..=8192).contains(&h) && w * h <= 12_800_000
}

fn decode_jpeg(bytes: &[u8]) -> Result<String> {
    use jpeg_decoder::{Decoder, PixelFormat};
    let mut decoder = Decoder::new(Cursor::new(bytes));
    decoder.set_max_decoding_buffer_size(40 * 1024 * 1024);
    decoder.read_info()?;
    let info = decoder.info().context("invalid_qr")?;
    let (w, h) = (u32::from(info.width), u32::from(info.height));
    ensure!(dimensions(w, h), "invalid_qr");
    let stride = match info.pixel_format {
        PixelFormat::L8 => 1,
        PixelFormat::RGB24 => 3,
        _ => anyhow::bail!("invalid_qr"),
    };
    let pixels = decoder.decode()?;
    decode_pixels(pixels, w, h, stride)
}

fn decode_png(bytes: &[u8]) -> Result<String> {
    let mut decoder = png::Decoder::new(Cursor::new(bytes));
    decoder.set_limits(png::Limits {
        bytes: 32 * 1024 * 1024,
    });
    decoder.set_transformations(png::Transformations::EXPAND | png::Transformations::STRIP_16);
    decoder.set_ignore_text_chunk(true);
    decoder.set_ignore_iccp_chunk(true);
    let mut reader = decoder.read_info()?;
    let (w, h) = reader.info().size();
    ensure!(
        dimensions(w, h) && reader.info().animation_control.is_none(),
        "invalid_qr"
    );
    let mut pixels = vec![0; reader.output_buffer_size().context("invalid_qr")?];
    let info = reader.next_frame(&mut pixels)?;
    ensure!(
        info.width == w && info.height == h && info.bit_depth == png::BitDepth::Eight,
        "invalid_qr"
    );
    let stride = info.color_type.samples();
    ensure!(
        (1..=4).contains(&stride) && info.buffer_size() == (w * h) as usize * stride,
        "invalid_qr"
    );
    decode_pixels(pixels, w, h, stride)
}

fn decode_pixels(mut pixels: Vec<u8>, w: u32, h: u32, stride: usize) -> Result<String> {
    ensure!(pixels.len() == (w * h) as usize * stride, "invalid_qr");
    for i in 0..(w * h) as usize {
        let p = &pixels[i * stride..][..stride];
        let gray = if stride <= 2 {
            p[0] as u32
        } else {
            (77 * p[0] as u32 + 150 * p[1] as u32 + 29 * p[2] as u32) >> 8
        };
        let alpha = if stride.is_multiple_of(2) {
            p[stride - 1] as u32
        } else {
            255
        };
        pixels[i] = (255 - (255 - gray) * alpha / 255) as u8;
    }
    pixels.truncate((w * h) as usize);
    let mut scanner = quircs::Quirc::default();
    let mut result = None;
    for code in scanner.identify(w as usize, h as usize, &pixels).flatten() {
        let Ok(data) = code.decode() else { continue };
        ensure!(
            result.is_none() && data.payload.len() <= MAX_CODE,
            "invalid_qr"
        );
        result = Some(String::from_utf8(data.payload)?);
    }
    result.context("invalid_qr")
}

pub(super) fn matrix(text: &str) -> Result<QrCode> {
    QrCode::encode_binary(text.as_bytes(), QrCodeEcc::Medium)
        .or_else(|_| QrCode::encode_binary(text.as_bytes(), QrCodeEcc::Low))
        .map_err(|_| anyhow::anyhow!("qr_too_large"))
}

pub(super) fn image(q: &QrCode) -> Result<Vec<u8>> {
    let width = (q.size() + 8) * 6;
    let mut bytes = Vec::new();
    let mut pixels = Vec::with_capacity((width * width) as usize);
    for y in 0..width {
        for x in 0..width {
            pixels.push(if q.get_module(x / 6 - 4, y / 6 - 4) {
                0
            } else {
                255
            });
        }
    }
    let mut encoder = png::Encoder::new(&mut bytes, width as u32, width as u32);
    encoder.set_color(png::ColorType::Grayscale);
    encoder.set_depth(png::BitDepth::Eight);
    encoder.write_header()?.write_image_data(&pixels)?;
    Ok(bytes)
}

pub fn emit(text: &str, path: Option<&Path>) -> Result<()> {
    let q = matrix(text)?;
    if let Some(path) = path {
        return write_once(path, &image(&q)?);
    }
    render(&q)
}

/// A clipped terminal QR can't be scanned. Retain the exact signed payload
/// while the user resizes or picks a *new* private PNG, even after a typo.
pub fn interactive(text: &str) -> Result<bool> {
    let q = matrix(text)?;
    let term = console::Term::stdout();
    let (height, width) = term.size();
    let columns = q.size() + 8;
    let lines = (columns + 1) / 2 + 6;
    let legacy = cfg!(windows) && !term.features().colors_supported();
    if legacy || i32::from(width) <= columns || i32::from(height) < lines {
        if legacy {
            println!("Use a PNG for this console / 当前控制台可能显示不全二维码，建议保存为 PNG");
        } else {
            println!(
                "QR needs / 二维码需要 {} × {lines}  ·  Current / 当前 {width} × {height}",
                columns + 1
            );
        }
        loop {
            println!(
                "New PNG path, or resize and press Enter / 输入新 PNG 路径，或放大窗口后回车显示"
            );
            let input = term.read_line()?;
            let path = input.trim();
            if path.is_empty() {
                break;
            }
            match write_once(Path::new(path), &image(&q)?) {
                Ok(()) => return Ok(true),
                Err(_) => println!("Cannot save or file exists / 无法保存或文件已存在，请换个路径"),
            }
        }
    }
    render(&q)?;
    Ok(false)
}

fn render(q: &QrCode) -> Result<()> {
    let out = std::io::stdout();
    let ansi = out.is_terminal() && std::env::var_os("NO_COLOR").is_none();
    #[cfg(windows)]
    let ansi = ansi && {
        use windows_sys::Win32::System::Console::{
            ENABLE_VIRTUAL_TERMINAL_PROCESSING, GetConsoleMode, GetStdHandle, STD_OUTPUT_HANDLE,
        };
        let mut mode = 0;
        // SAFETY: query the borrowed handle. Leave the caller's console settings alone.
        unsafe {
            GetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), &mut mode) != 0
                && mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING != 0
        }
    };
    let mut out = out.lock();
    for y in (-4..q.size() + 4).step_by(2) {
        if ansi {
            write!(out, "\x1b[30;107m")?;
        }
        for x in -4..q.size() + 4 {
            let parts = (q.get_module(x, y), q.get_module(x, y + 1));
            let glyph = match parts {
                (true, true) => '█',
                (true, false) => '▀',
                (false, true) => '▄',
                _ => ' ',
            };
            write!(out, "{glyph}")?;
        }
        if ansi {
            write!(out, "\x1b[0m")?;
        }
        writeln!(out)?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn terminal_png_and_mobile_keep_the_signed_bytes() {
        for raw in [
            format!("awapair1.{}.YWJj", B64.encode([45u8; 600])),
            format!("awa2.{}", B64.encode([119u8; 1400])),
            format!("awaverify1.{}.{}", "ab".repeat(32), "cd".repeat(32)),
        ] {
            let text = pack(&raw).unwrap();
            let png = image(&matrix(&text).unwrap()).unwrap();
            assert_eq!(unpack(&decode_png(&png).unwrap()).unwrap(), raw);
        }
    }
    #[test]
    fn one_frame_only() {
        let encoded = compress(&B64.encode([65; 6145])).unwrap();
        assert!(expand(&encoded, 6144).is_err());
        let mut bytes = B64.decode(encoded).unwrap();
        assert!(expand(&B64.encode(&bytes[0..bytes.len() - 1]), 6145).is_err());
        bytes.push(0);
        assert!(expand(&B64.encode(bytes), 6145).is_err());
        assert!(pack("https://untrusted.invalid").is_err());
        assert!(unpack("awashare1.4.YQ").is_err());
        assert!(decode_png(&[0; 100]).is_err());
    }
}
