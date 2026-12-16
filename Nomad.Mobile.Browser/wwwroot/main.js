// Starts the app, and if it can't, says why on the page instead of leaving "Loading Nomad…" up forever.
function report(title, detail) {
    const box = document.getElementById('nomad-loading') || document.body;
    box.innerHTML = '';
    const h = document.createElement('div');
    h.textContent = title;
    h.style.fontWeight = '600';
    h.style.marginBottom = '8px';
    const p = document.createElement('div');
    p.textContent = detail;
    p.style.whiteSpace = 'pre-wrap';
    p.style.fontSize = '13px';
    p.style.maxWidth = '640px';
    box.append(h, p);
}

function browserProblem() {
    if (typeof WebAssembly === 'undefined') {
        return 'This browser has WebAssembly switched off, and Nomad runs on it. In Microsoft Edge that is usually "Enhance your security on the web" '
            + '(Settings › Privacy, search, and services): add this site under its Exceptions, or set it to Balanced, then reload. '
            + 'If those settings are greyed out, your employer has locked them.';
    }
    try {
        // SIMD: .NET's runtime needs it; a module using one v128 instruction validates only where it is supported.
        const simd = new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0, 1, 5, 1, 96, 0, 1, 123, 3, 2, 1, 0, 10, 10, 1, 8, 0, 65, 0, 253, 15, 253, 98, 11]);
        if (!WebAssembly.validate(simd)) {
            return 'This browser is too old for Nomad (no WebAssembly SIMD). Update it, or use a current Edge, Chrome or Firefox.';
        }
    } catch (e) {
        return 'WebAssembly is blocked in this browser: ' + e;
    }
    return null;
}

// Some work networks stop .wasm and .dll downloads (by name, type or content) before they leave the building, and the fetch
// just fails. Each app file is tried plainly first; if that fails, or a filter answers with a page of its own, it is asked
// for again from the gate's /_r/ address as base64 text of its gzip copy and decoded here.
const blocked = [];
const recovered = [];

async function plainOrDisguised(type, name, url, integrity) {
    try {
        const r = await fetch(url, integrity ? { integrity, cache: 'no-cache' } : { cache: 'no-cache' });
        const ctype = r.headers.get('Content-Type') || '';
        if (r.ok && !ctype.startsWith('text/html')) {
            return r;
        }
    } catch {
        // Fall through to the disguised copy.
    }

    try {
        const path = new URL(url, location.href).pathname;
        const r = await fetch('/_r' + path, { cache: 'default' });
        if (!r.ok) {
            throw new Error('HTTP ' + r.status);
        }
        const gz = r.headers.get('X-Nomad-Gz') === '1';
        const text = (await r.text()).trim();
        let bytes = await (await fetch('data:application/octet-stream;base64,' + text)).blob();
        if (gz) {
            bytes = await new Response(bytes.stream().pipeThrough(new DecompressionStream('gzip'))).blob();
        }
        recovered.push(name);
        return new Response(bytes, { headers: { 'Content-Type': type === 'dotnetwasm' ? 'application/wasm' : 'application/octet-stream' } });
    } catch (e) {
        blocked.push(name + ' (' + e + ')');
        throw e;
    }
}

function loadResource(type, name, url, integrity) {
    // The runtime's scripts are imported as modules and need a URL; everything else comes through here.
    return type === 'dotnetjs' ? null : plainOrDisguised(type, name, url, integrity);
}

function failureText(e) {
    let text = String(e?.stack || e);
    if (blocked.length) {
        text = 'These app files could not be downloaded, even disguised:\n' + blocked.slice(0, 20).join('\n') + '\n\n' + text;
    }
    if (recovered.length) {
        text = recovered.length + ' files were blocked plainly but came through disguised.\n\n' + text;
    }
    return text;
}

window.addEventListener('unhandledrejection', e => report("Nomad couldn't start.", failureText(e.reason)));
window.addEventListener('error', e => report("Nomad couldn't start.", String(e.error?.stack || e.message)));

const problem = browserProblem();
if (problem) {
    report("Nomad can't run in this browser.", problem);
} else {
    try {
        const { dotnet } = await import('./_framework/dotnet.js');
        const runtime = await dotnet
            .withDiagnosticTracing(false)
            .withApplicationArgumentsFromQuery()
            .withResourceLoader(loadResource)
            .create();
        const config = runtime.getConfig();
        await runtime.runMain(config.mainAssemblyName, [globalThis.location.href]);
    } catch (e) {
        report("Nomad couldn't start.", failureText(e));
    }
}
