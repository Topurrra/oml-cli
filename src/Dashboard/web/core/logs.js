// The Clear button of a log: it asks the server what the log's files are (GET logs?log=<key>), names them in a confirm
// dialog that says it cannot be undone, then deletes them (POST logs/clear). Only the server's allow-list of oml's own
// logs can be cleared, by key: the page never sends a file path.
import { api } from './api.js';
import { toast } from './ui.js';
import { iconButton } from './table.js';

const BLURB = {
  usage: 'oml learn, memory recall and the Agent activity summary learn from this log; they start again from nothing.',
  code: 'oml code get no longer finds these programs. Programs that run or wait for an approval keep their logs.',
};

// key: 'usage' or 'code'; dir(): the project folder for 'code' (empty: where the dashboard started); done(): reload.
export function clearLogButton(key, label, dir, done) {
  const button = iconButton('trash', label, async () => {
    const q = 'logs?log=' + encodeURIComponent(key) + (dir && dir() ? '&dir=' + encodeURIComponent(dir()) : '');
    let info;
    try { info = await api(q); } catch (e) { toast(String(e.message || e)); return; }
    const files = info.files || [];
    if (!files.length) { toast('Nothing to clear: ' + info.title + ' has no files in ' + info.where + '.'); return; }
    const list = files.length <= 6 ? files.join('\n') : files.slice(0, 5).join('\n') + `\n… and ${files.length - 5} more in ${info.where}`;
    if (!confirm(`Delete ${info.title}? This cannot be undone.\n\n${list}\n\n${BLURB[key] || ''}`)) return;
    button.disabled = true;
    try {
      const r = await api('logs/clear', { log: key, dir: dir && dir() ? dir() : undefined });
      const failed = r.failed || [];
      toast(failed.length ? `Deleted ${r.deleted.length}; ${failed.length} could not be deleted (in use?)` : `Deleted ${r.deleted.length} file${r.deleted.length === 1 ? '' : 's'}`);
      if (done) await done(r);
    } catch (e) { toast(String(e.message || e)); }
    finally { button.disabled = false; }
  }, { small: true });
  button.dataset.log = key;
  return button;
}
