const downloads = new Map();
let nextDownloadId = 1;

export function getOrigin() {
    return window.location.origin + '/';
}

export function hideLoading() {
    document.getElementById('nomad-loading')?.remove();
}

export function storageGet(key) {
    try {
        return window.localStorage.getItem(key);
    } catch {
        return null;
    }
}

export function storageSet(key, value) {
    try {
        window.localStorage.setItem(key, value);
    } catch {
        // Ignore storage quota or private-mode restrictions.
    }
}

export function storageRemove(key) {
    try {
        window.localStorage.removeItem(key);
    } catch {
        // Ignore storage restrictions.
    }
}

function clickDownload(url, name) {
    const a = document.createElement('a');
    a.href = url;
    a.download = name;
    a.rel = 'noopener';
    a.style.display = 'none';
    document.body.appendChild(a);
    a.click();
    a.remove();
}

export function saveDownload(name, mimeType, bytes) {
    const blob = new Blob([bytes], { type: mimeType || 'application/octet-stream' });
    const url = URL.createObjectURL(blob);
    const id = String(nextDownloadId++);
    downloads.set(id, { url, name });
    clickDownload(url, name);
    return id;
}

export function triggerDownload(id) {
    const entry = downloads.get(id);
    if (!entry) return false;
    clickDownload(entry.url, entry.name);
    return true;
}

export async function copyText(text) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
        try {
            await navigator.clipboard.writeText(text);
            return;
        } catch {
            // Fall through to legacy copy path.
        }
    }
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.setAttribute('readonly', '');
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    try {
        document.execCommand('copy');
    } finally {
        ta.remove();
    }
}
