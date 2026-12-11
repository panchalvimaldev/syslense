// Hover readout for SysLense charts. Local module, no dependencies, no network calls.
// Reports the pointer position to .NET as a fraction (0..1) of the plot width, or -1 when it leaves.

export function attach(overlay, dotnet) {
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

    const onMove = (e) => {
        const f = fraction(e);
        // Throttle round trips to the server; always deliver the last position.
        clearTimeout(trailing);
        if (performance.now() - lastHover > 80) {
            sendHover(f);
        } else {
            trailing = setTimeout(() => sendHover(f), 90);
        }
    };

    const onLeave = () => {
        clearTimeout(trailing);
        sendHover(-1);
    };

    overlay.addEventListener('mousemove', onMove);
    overlay.addEventListener('mouseleave', onLeave);

    return {
        dispose() {
            clearTimeout(trailing);
            overlay.removeEventListener('mousemove', onMove);
            overlay.removeEventListener('mouseleave', onLeave);
        }
    };
}
