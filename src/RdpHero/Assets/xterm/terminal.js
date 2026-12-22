// Bridge between xterm.js and RDP Hero (TerminalControl.xaml.cs).
const terminalElement = document.getElementById('terminal');
// Set by RDP Hero before the page loads, and again when the user changes a setting.
const settings = window.rdpHeroOptions;
const term = new Terminal({
    cursorBlink: settings.cursorBlink,
    fontSize: settings.fontSize,
    fontFamily: settings.fontFamily,
    scrollback: settings.scrollback,
    theme: {
        background: '#09111d',
        foreground: '#cccccc',
        cursor: '#cccccc',
    },
});

const fitAddon = new FitAddon.FitAddon();
term.loadAddon(fitAddon);
term.open(terminalElement);
fitAddon.fit();

let lastCols = 0;
let lastRows = 0;

function sendResize() {
    const dims = fitAddon.proposeDimensions();
    if (!dims || isNaN(dims.cols) || isNaN(dims.rows)) {
        return;
    }
    if (dims.cols !== lastCols || dims.rows !== lastRows) {
        lastCols = dims.cols;
        lastRows = dims.rows;
        window.chrome.webview.postMessage({ type: 'resize', cols: dims.cols, rows: dims.rows });
    }
}

term.onData((data) => {
    window.chrome.webview.postMessage({ type: 'input', data: data });
});

term.onResize(() => {
    sendResize();
});

new ResizeObserver(() => {
    fitAddon.fit();
    sendResize();
}).observe(document.body);

// Clipboard access stays with RDP Hero: the page sends the selection, or asks for a paste.
function copySelection() {
    if (term.hasSelection()) {
        window.chrome.webview.postMessage({ type: 'copy', data: term.getSelection() });
    }
}

function requestPaste() {
    window.chrome.webview.postMessage({ type: 'paste' });
}

term.attachCustomKeyEventHandler((event) => {
    if (event.ctrlKey && event.shiftKey && !event.altKey && (event.code === 'KeyC' || event.code === 'KeyV')) {
        event.preventDefault();
        if (event.type === 'keydown') {
            if (event.code === 'KeyC') copySelection(); else requestPaste();
        }
        return false;
    }
    return true;
});

// Shift+Insert and other browser pastes take the same route, so the line-break question covers them too.
document.addEventListener('paste', (event) => {
    event.preventDefault();
    event.stopImmediatePropagation();
    requestPaste();
}, true);

document.addEventListener('mouseup', (event) => {
    if (event.button === 0 && settings.copyOnSelect) setTimeout(copySelection, 0);
});

document.addEventListener('contextmenu', (event) => {
    event.preventDefault();
    // Programs like vim or htop get the click themselves; Shift overrides that, as it does for selecting.
    if (!settings.rightClickPaste || (term.modes.mouseTrackingMode !== 'none' && !event.shiftKey)) return;
    if (term.hasSelection()) {
        copySelection();
        term.clearSelection();
    } else {
        requestPaste();
    }
});

term.focus();

window.chrome.webview.addEventListener('message', (event) => {
    const message = event.data;
    if (!message || typeof message !== 'object') {
        return;
    }

    switch (message.type) {
        case 'output': {
            const binary = atob(message.data);
            const bytes = new Uint8Array(binary.length);
            for (let i = 0; i < binary.length; i++) {
                bytes[i] = binary.charCodeAt(i);
            }
            // RDP Hero sends the next batch only after this one is drawn.
            term.write(bytes, () => window.chrome.webview.postMessage({ type: 'ack' }));
            break;
        }
        case 'options':
            Object.assign(settings, message.options);
            for (const name of ['cursorBlink', 'fontSize', 'fontFamily', 'scrollback']) {
                term.options[name] = settings[name];
            }
            fitAddon.fit();
            sendResize();
            break;
        case 'paste':
            term.paste(message.data);
            term.focus();
            break;
        case 'clear':
            term.clear();
            break;
        case 'reset':
            term.reset();
            fitAddon.fit();
            sendResize();
            break;
    }
});

window.chrome.webview.postMessage({
    type: 'ready',
    cols: term.cols,
    rows: term.rows,
});
