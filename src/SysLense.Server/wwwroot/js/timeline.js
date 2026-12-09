// Drag-to-zoom and hover for the SysLense timeline. Local module, no dependencies, no network calls.
// Reports positions to .NET as fractions (0..1) of the plot width.

export function attach(overlay, dotnet) {
    const selection = overlay.querySelector('.tl-selection');
    let start = null;
    let lastHover = 0;
    let trailing = null;

    const fraction = (e) => {
        const r = overlay.getBoundingClientRect();
        return r.width > 0 ? Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)) : 0;
    };

    const sendHover = (f) => {
        lastHover = performance.now();
        dotnet.invokeMethodAsync('OnHover', f).catch(() => { });
    };

    const onDown = (e) => {
        if (e.button !== 0) return;
        start = fraction(e);
        selection.style.left = (start * 100) + '%';
        selection.style.width = '0';
        selection.hidden = false;
        e.preventDefault();
    };

    const onMove = (e) => {
        const f = fraction(e);
        if (start !== null) {
            const a = Math.min(start, f), b = Math.max(start, f);
            selection.style.left = (a * 100) + '%';
            selection.style.width = ((b - a) * 100) + '%';
        }
        // Throttle round trips to the server; always deliver the last position.
        clearTimeout(trailing);
        if (performance.now() - lastHover > 80) {
            sendHover(f);
        } else {
            trailing = setTimeout(() => sendHover(f), 90);
        }
    };

    const onUp = (e) => {
        if (start === null) return;
        const f = fraction(e);
        const a = Math.min(start, f), b = Math.max(start, f);
        start = null;
        selection.hidden = true;
        if (b - a > 0.01) {
            dotnet.invokeMethodAsync('OnSelect', a, b).catch(() => { });
        }
    };

    const onLeave = () => {
        clearTimeout(trailing);
        if (start === null) sendHover(-1);
    };

    overlay.addEventListener('mousedown', onDown);
    overlay.addEventListener('mousemove', onMove);
    overlay.addEventListener('mouseleave', onLeave);
    window.addEventListener('mouseup', onUp);

    return {
        dispose() {
            clearTimeout(trailing);
            overlay.removeEventListener('mousedown', onDown);
            overlay.removeEventListener('mousemove', onMove);
            overlay.removeEventListener('mouseleave', onLeave);
            window.removeEventListener('mouseup', onUp);
        }
    };
}
