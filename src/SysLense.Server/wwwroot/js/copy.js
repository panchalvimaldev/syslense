// "Copy for AI": copies the text of a textarea to the clipboard. Local module, no dependencies, no network calls.

export async function copy(box) {
    try {
        await navigator.clipboard.writeText(box.value);
        return true;
    } catch {
        // Clipboard API not allowed: select the text so Ctrl+C works.
        box.focus();
        box.select();
        return false;
    }
}
