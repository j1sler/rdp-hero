// Loaded first: reports a script that fails to load or start to RDP Hero.
window.addEventListener('error', event => window.chrome.webview.postMessage({
    type: 'error', message: event.message || 'Failed to load terminal scripts'
}));
