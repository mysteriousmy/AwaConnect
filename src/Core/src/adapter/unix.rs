use anyhow::{Result, ensure};
use std::{
    fs::File,
    io::{Read, Write},
    os::fd::AsRawFd,
};
use tokio::io::{Interest, unix::AsyncFd};
pub struct Device {
    fd: AsyncFd<File>,
    #[cfg(not(target_os = "android"))]
    pub name: String,
    #[cfg(target_os = "linux")]
    pub rules: Option<super::linux::Rules>,
    #[cfg(target_os = "linux")]
    pub bridge: Option<super::linux::Bridge>,
    #[cfg(target_os = "linux")]
    pub exit: Option<super::linux::Policy>,
}

impl Device {
    pub fn new(file: File) -> Result<Self> {
        // SAFETY: fcntl accesses a descriptor owned by file with no pointer argument.
        unsafe {
            let flags = libc::fcntl(file.as_raw_fd(), libc::F_GETFL);
            ensure!(
                flags >= 0
                    && libc::fcntl(file.as_raw_fd(), libc::F_SETFL, flags | libc::O_NONBLOCK) >= 0,
                "adapter_denied"
            );
        }
        // SAFETY: file is exclusively owned here and remains nonblocking.
        let fd = unsafe {
            AsyncFd::register_with_interest(file, Interest::READABLE | Interest::WRITABLE)?
        };
        Ok(Self {
            fd,
            #[cfg(not(target_os = "android"))]
            name: String::new(),
            #[cfg(target_os = "linux")]
            rules: None,
            #[cfg(target_os = "linux")]
            bridge: None,
            #[cfg(target_os = "linux")]
            exit: None,
        })
    }
    pub async fn read<'a>(&self, buf: &'a mut [u8]) -> Result<&'a [u8]> {
        let n = self
            .fd
            .async_io(Interest::READABLE, |mut f| f.read(buf))
            .await?;
        ensure!(n > 0, "adapter_unavailable");
        #[cfg(target_os = "macos")]
        {
            if n < 5
                || !(buf[..4] == (libc::AF_INET as u32).to_be_bytes() && buf[4] >> 4 == 4
                    || buf[..4] == (libc::AF_INET6 as u32).to_be_bytes() && buf[4] >> 4 == 6)
            {
                return Ok(&[]);
            }
            Ok(&buf[4..n])
        }
        #[cfg(not(target_os = "macos"))]
        Ok(&buf[..n])
    }
    pub async fn write(&self, frame: &mut [u8]) -> Result<()> {
        #[cfg(target_os = "macos")]
        {
            let family = if frame[4] >> 4 == 6 {
                libc::AF_INET6
            } else {
                libc::AF_INET
            };
            frame[..4].copy_from_slice(&(family as u32).to_be_bytes());
        }
        #[cfg(not(target_os = "macos"))]
        let frame = &frame[4..];
        let sent = self
            .fd
            .async_io(Interest::WRITABLE, |mut f| f.write(frame))
            .await?;
        ensure!(sent == frame.len(), "adapter_unavailable");
        Ok(())
    }
}

#[cfg(target_os = "android")]
pub fn android(fd: i32) -> Result<Device> {
    use std::os::fd::FromRawFd;
    ensure!(fd >= 0, "adapter_denied");
    // SAFETY: caller holds the ParcelFileDescriptor until run returns. The
    // duplicate is independently owned, never closing an arbitrary caller FD.
    let owned = unsafe { libc::fcntl(fd, libc::F_DUPFD_CLOEXEC, 3) };
    ensure!(owned >= 0, "adapter_denied");
    Device::new(unsafe { File::from_raw_fd(owned) })
}

#[cfg(not(target_os = "android"))]
pub fn command(prog: &str, args: &[&str]) -> Result<String> {
    let out = std::process::Command::new(prog)
        .args(args)
        .env_clear()
        .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
        .env("LC_ALL", "C")
        .output()?;
    ensure!(out.status.success(), "adapter_denied");
    Ok(String::from_utf8(out.stdout)?)
}
