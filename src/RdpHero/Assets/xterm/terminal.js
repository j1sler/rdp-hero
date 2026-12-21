// Bridge between xterm.js and RDP Hero (TerminalControl.xaml.cs).
const terminalElement = document.getElementById('terminal');
const term = new Terminal({
    cursorBlink: true,
    fontSize: 14,
    fontFamily: 'Cascadia Mono, Consolas, Courier New, monospace',
    scrollback: 5000,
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
