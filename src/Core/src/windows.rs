//! Windows-only operating system boundaries. The pipe is local, private to the
//! service account, and tied to the PID in the DPAPI-protected IPC record.
use crate::model::{id, is_hex};
use anyhow::{Result, ensure};
use std::{io, mem, os::windows::io::AsRawHandle, ptr, time::Duration};
use tokio::net::windows::named_pipe::{
    ClientOptions, NamedPipeClient, NamedPipeServer, ServerOptions,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, LocalFree},
    Security::{
        Authorization::{
            ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW,
            SDDL_REVISION_1,
        },
        Cryptography::{
            CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
        },
        GetTokenInformation, SECURITY_ATTRIBUTES, TOKEN_QUERY, TOKEN_USER, TokenUser,
    },
    Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle},
    System::{
        Pipes::GetNamedPipeServerProcessId,
        SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX},
        Threading::{GetCurrentProcess, GetProcessHandleCount, OpenProcessToken},
    },
};
use zeroize::{Zeroize, Zeroizing};

/// One snapshot before selecting a temporary socket budget. Reads only
/// this process's handle count and available physical memory in MiB.
pub(crate) fn socket_resources() -> Option<(u32, u64)> {
    let mut handles = 0;
    let mut memory = MEMORYSTATUSEX {
        dwLength: mem::size_of::<MEMORYSTATUSEX>() as u32,
        ..Default::default()
    };
    // SAFETY: the process pseudo-handle is borrowed. Both outputs are
    // writable for the whole call and the struct size is set above.
    let ok = unsafe {
        GetProcessHandleCount(GetCurrentProcess(), &mut handles) != 0
            && GlobalMemoryStatusEx(&mut memory) != 0
    };
    ok.then_some((handles, memory.ullAvailPhys >> 20))
}

/// Query the open handle, even when the name was changed during the open.
pub fn single_link(file: &impl AsRawHandle) -> bool {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: file is borrowed for this synchronous read-only query.
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) };
    ok != 0 && info.nNumberOfLinks == 1
}

/// Scope is the current logon account. Do not use CRYPTPROTECT_LOCAL_MACHINE.
pub fn protect(bytes: &[u8], encrypt: bool) -> Result<Zeroizing<Vec<u8>>> {
    let input = CRYPT_INTEGER_BLOB {
        cbData: bytes.len().try_into()?,
        pbData: bytes.as_ptr().cast_mut(),
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: DPAPI reads the input synchronously and returns a LocalAlloc
    // buffer. No pointer lives past the call and no UI is permitted.
    let ok = unsafe {
        if encrypt {
            CryptProtectData(
                &input,
                ptr::null(),
                ptr::null(),
                ptr::null(),
                ptr::null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        } else {
            CryptUnprotectData(
                &input,
                ptr::null_mut(),
                ptr::null(),
                ptr::null(),
                ptr::null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        }
    };
    ensure!(ok != 0 && !output.pbData.is_null(), "protected_store");
    // SAFETY: the returned buffer is valid for exactly cbData bytes. Copy
    // into the zeroizing owner before wiping and freeing the system buffer.
    unsafe {
        let result = std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
        let copy = Zeroizing::new(result.to_vec());
        result.zeroize();
        LocalFree(output.pbData.cast());
        Ok(copy)
    }
}

pub(crate) fn user_sid() -> io::Result<String> {
    let mut token = ptr::null_mut();
    // TOKEN_USER plus the SID. A SID contains at most 15 sub-authorities.
    // usize gives pointer alignment on both 64-bit Windows targets.
    let mut data = [0usize; 128];
    let mut actual = 0;
    // SAFETY: GetTokenInformation is passed the size of a live aligned
    // buffer. Only the copied data is used after closing our token handle.
    unsafe {
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err(io::Error::last_os_error());
        }
        let ok = GetTokenInformation(
            token,
            TokenUser,
            data.as_mut_ptr().cast(),
            mem::size_of_val(&data) as u32,
            &mut actual,
        );
        let error = io::Error::last_os_error();
        CloseHandle(token);
        if ok == 0 {
            return Err(error);
        }
        let mut text = ptr::null_mut();
        let entry = &*data.as_ptr().cast::<TOKEN_USER>();
        if ConvertSidToStringSidW(entry.User.Sid, &mut text) == 0 {
            return Err(io::Error::last_os_error());
        }
        // Only Windows-supplied null-terminated SID text reaches this loop.
        let mut len = 0;
        while *text.add(len) != 0 {
            len += 1;
        }
        let sid = String::from_utf16(std::slice::from_raw_parts(text, len));
        LocalFree(text.cast());
        sid.map_err(|_| io::ErrorKind::InvalidData.into())
    }
}

fn create_pipe(name: &str, acl: &[u16], first: bool) -> io::Result<NamedPipeServer> {
    let mut descriptor = ptr::null_mut();
    // SAFETY: acl is nul-terminated SDDL. Windows copies the descriptor in
    // CreateNamedPipeW. It is freed on both success and failure.
    unsafe {
        if ConvertStringSecurityDescriptorToSecurityDescriptorW(
            acl.as_ptr(),
            SDDL_REVISION_1,
            &mut descriptor,
            ptr::null_mut(),
        ) == 0
        {
            return Err(io::Error::last_os_error());
        }
        let mut attributes = SECURITY_ATTRIBUTES {
            nLength: mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: descriptor,
            bInheritHandle: 0,
        };
        let result = ServerOptions::new()
            .first_pipe_instance(first)
            .reject_remote_clients(true)
            .create_with_security_attributes_raw(name, ptr::from_mut(&mut attributes).cast());
        LocalFree(descriptor);
        result
    }
}

pub struct Listener {
    name: String,
    acl: Vec<u16>,
    next: NamedPipeServer,
}
impl Listener {
    pub fn bind() -> io::Result<(Self, String)> {
        let reference = id(16);
        let name = format!(r"\\.\pipe\awaconnect-{reference}");
        // SCM can use the Administrators group as its default owner. Keep
        // ownership and access tied to this account for CurrentUserOnly.
        let sid = user_sid()?;
        let acl: Vec<_> = format!("O:{sid}D:P(A;;GA;;;{sid})\0")
            .encode_utf16()
            .collect();
        let next = create_pipe(&name, &acl, true)?;
        Ok((Self { name, acl, next }, reference))
    }
    pub async fn accept(&mut self) -> io::Result<(NamedPipeServer, ())> {
        self.next.connect().await?;
        // Keep one owned instance open continuously, even between clients.
        let upcoming = create_pipe(&self.name, &self.acl, false)?;
        Ok((mem::replace(&mut self.next, upcoming), ()))
    }
}

pub async fn connect(reference: &str, expected_pid: u32) -> Result<NamedPipeClient> {
    ensure!(
        is_hex(reference, 32) && expected_pid != 0,
        "agent_unavailable"
    );
    let name = format!(r"\\.\pipe\awaconnect-{reference}");
    for _ in 0..80 {
        let client = match ClientOptions::new().open(&name) {
            Ok(pipe) => pipe,
            Err(e) if e.raw_os_error() == Some(231) => {
                tokio::time::sleep(Duration::from_millis(10)).await;
                continue;
            }
            Err(_) => break,
        };
        let mut pid = 0;
        // SAFETY: the client owns an open pipe until the check completes.
        let ok = unsafe { GetNamedPipeServerProcessId(client.as_raw_handle(), &mut pid) };
        ensure!(ok != 0 && pid == expected_pid, "agent_unavailable");
        return Ok(client);
    }
    anyhow::bail!("agent_unavailable")
}
