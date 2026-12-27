import { createAwAuiRuntime } from './_content/AwAUI.Browser/awaui-boot.js';

globalThis.awaOrigin = () => location.origin;
globalThis.awaVisible = () => !document.hidden;
// Keep the File handle local to this prompt. Never insert the name or
// contents into the DOM, the URL, a global file registry, or browser storage.
globalThis.awaPickInvitation = limit => pickLocal(limit, false);
globalThis.awaPickPairImage = async (limit, clipboard) => {
    if (!clipboard) return pickLocal(limit, true);
    let items;
    try { items = await navigator.clipboard.read(); } catch { return null; }
    for (const item of items) {
        if (!item.types.includes("image/png")) continue;
        const file = await item.getType("image/png");
        if (file.size < 1 || file.size > limit) throw new Error();
        return {bytes: new Uint8Array(await file.arrayBuffer())};
    }
    return null;
};
globalThis.awaCopyPairImage = async png => {
    try {
        const blob = new Blob([png], {type:"image/png"});
        await navigator.clipboard.write([new ClipboardItem({"image/png":blob})]);
        return true;
    } catch { return false; }
};
globalThis.awaDownloadPair = (data, name, png) => {
    const type = png ? "image/png" : "application/octet-stream";
    const url = URL.createObjectURL(new Blob([data], {type}));
    try {
        const link = document.createElement("a");
        link.href = url;
        link.download = name;
        link.click();
    } finally { setTimeout(() => URL.revokeObjectURL(url), 1000); }
};
const pickLocal = (limit, image) => new Promise((resolve, reject) => {
    const picker = document.createElement("input");
    picker.type = "file";
    if (image) picker.accept = "image/png,image/jpeg";
    picker.oncancel = () => resolve(null);
    picker.onchange = async () => {
        const file = picker.files?.[0];
        picker.value = "";
        if (!file) return resolve(null);
        try {
            if (file.size < 1 || file.size > limit) throw new Error();
            const bytes = new Uint8Array(await file.slice(0, limit + 1).arrayBuffer());
            if (bytes.byteLength > limit) throw new Error();
            if (image) return resolve({bytes});
            try {
                resolve(new TextDecoder("utf-8", {fatal: true}).decode(bytes));
            } finally { bytes.fill(0); }
        } catch { reject(new Error("Cannot read invitation")); }
    };
    picker.click();
});
const splash = document.getElementById("boot");
try {
    const runtime = await createAwAuiRuntime({compressedWasmFallback:"off"});
    await runtime.runMain(runtime.getConfig().mainAssemblyName, []);
    splash.remove();
} catch {
    splash.querySelector("span").textContent = "控制台启动失败，请检查静态资源和浏览器对 WebAssembly 的支持。";
}
