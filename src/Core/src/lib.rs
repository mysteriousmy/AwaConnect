//! Shared authenticated transport and local control for AwaConnect.
mod adapter;
#[cfg(any(target_os = "android", test))]
mod android_key;
#[cfg(any(target_os = "android", test))]
mod android_web;
mod api;
mod attempt;
mod carriers;
mod catalog;
mod cli;
mod connectivity;
mod control;
mod coord;
mod dial;
mod direct;
mod engine;
mod flow;
mod fragments;
mod gateway;
mod helper;
mod http;
mod identity;
mod interfaces;
mod lan;
mod local;
mod mesh;
mod model;
mod offline;
mod pairing;
mod personal;
#[cfg(any(windows, test))]
mod portable_udp;
mod pump;
mod routes;
#[cfg(test)]
mod security_tests;
mod store;
mod streaming;
mod stun;
mod tcp;
mod updates;
#[cfg(windows)]
mod windows;

use tokio_util::sync::CancellationToken;

pub fn main() -> i32 {
    cli::run(std::env::args(), None)
}

/// Opaque to the host. Each foreground service has its own lifetime.
pub struct RunContext(
    CancellationToken,
    #[cfg(target_os = "android")] std::sync::OnceLock<adapter::Vpn>,
);

/// Attach the local VpnService factory to this invocation only. Never accept
/// callback addresses in argv, IPC plans or from an authenticated peer.
///
/// # Safety
/// The caller holds the context, function and opaque cookie until awa_run_v1
/// returns. Register once before starting that call. The returned descriptor
/// stays owned by the host for the remainder of the call.
#[cfg(target_os = "android")]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_android_vpn_v1(
    context: *const RunContext,
    factory: Option<extern "C" fn(usize) -> i32>,
    cookie: usize,
) -> i32 {
    // SAFETY: the host retains this invocation until the blocking run returns.
    let (Some(ctx), Some(open)) = (unsafe { context.as_ref() }, factory) else {
        return 2;
    };
    if ctx.1.set(adapter::Vpn { open, cookie }).is_ok() {
        0
    } else {
        2
    }
}

/// Allocate before registering the host's cancellation callback so an early
/// stop cannot be lost while opening the profile or building the runtime.
#[unsafe(no_mangle)]
pub extern "C" fn awa_create_v1() -> *mut RunContext {
    Box::into_raw(Box::new(RunContext(
        CancellationToken::new(),
        #[cfg(target_os = "android")]
        std::sync::OnceLock::new(),
    )))
}

/// Run one command synchronously. The buffer is UTF-8 JSON containing argv,
/// without an executable name. No pointer survives this call.
///
/// # Safety
/// The handle must be from awa_create_v1, valid for the call and used for
/// one run only. The buffer must remain readable for at least `length` bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_run_v1(
    context: *const RunContext,
    args: *const u8,
    length: usize,
) -> i32 {
    if context.is_null() || args.is_null() || length == 0 || length > 64 * 1024 {
        return 2;
    }
    std::panic::catch_unwind(|| {
        // SAFETY: the C ABI contract above guarantees this range for the call.
        let input = unsafe { std::slice::from_raw_parts(args, length) };
        let Ok(values) = serde_json::from_slice::<Vec<String>>(input) else {
            return 2;
        };
        // SAFETY: the host retains the handle during this call.
        let invocation = unsafe { &*context };
        cli::run(
            std::iter::once("awaconnect".to_owned()).chain(values),
            Some(invocation),
        )
    })
    .unwrap_or(1)
}

/// May run concurrently with awa_run_v1, or before it starts.
///
/// # Safety
/// A non-null handle must remain live for the entire call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_stop_v1(context: *const RunContext) {
    // SAFETY: the host retains the handle until this callback returns.
    if let Some(context) = unsafe { context.as_ref() } {
        context.0.cancel();
    }
}

/// # Safety
/// Release a handle exactly once after all stop and run calls have returned.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_free_v1(context: *mut RunContext) {
    if !context.is_null() {
        // SAFETY: the pointer was created with Box::into_raw in awa_create_v1.
        drop(unsafe { Box::from_raw(context) });
    }
}
