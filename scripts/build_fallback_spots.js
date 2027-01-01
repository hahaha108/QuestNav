// 从 Questionable 的 QuestPaths JSON 生成兜底点位表 fallback_spots.json。
// 收录所有带有效 Position 的步骤（按 QuestId:Sequence 分组），仅在运行时
// “HUD 标记 / 游戏 TodoParams / 区域型 spots 表”都没给出目标时作为最后兜底，
// 用于那些游戏表没有目标位置（ToDoLocation 为空、无 HUD 标记）的交互物步骤。
//
// 用法: node build_fallback_spots.js <QuestPaths 目录> <输出 fallback_spots.json>
const fs = require('fs'), path = require('path');
const root = process.argv[2], outFile = process.argv[3];
if (!root || !outFile) {
  console.error('usage: node build_fallback_spots.js <QuestPathsDir> <out.json>');
  process.exit(1);
}

function walk(d, out = []) {
  for (const e of fs.readdirSync(d, { withFileTypes: true })) {
    const p = path.join(d, e.name);
    if (e.isDirectory()) walk(p, out);
    else if (e.name.toLowerCase().endsWith('.json')) out.push(p);
  }
  return out;
}
const r2 = v => Math.round(v * 100) / 100;

const out = {};
let files = 0, entries = 0, spots = 0;
const seenFile = new Set();
for (const f of walk(root)) {
  const base = path.basename(f);
  const m = base.match(/^(\d+)[_\-\s]/) || base.match(/^(\d+)\.json$/i);
  if (!m) continue;
  const qid = parseInt(m[1], 10);
  if (!(qid > 0 && qid <= 65535)) continue;
  if (seenFile.has(qid)) continue; // 同一任务只取第一个文件（与 build_spots 一致）
  seenFile.add(qid);
  let j;
  try { j = JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '')); } catch { continue; }
  if (!Array.isArray(j.QuestSequence)) continue;
  files++;
  for (const s of j.QuestSequence) {
    if (!s || typeof s.Sequence !== 'number' || !Array.isArray(s.Steps)) continue;
    const list = [];
    const seen = new Map();
    for (const st of s.Steps) {
      if (!st || st.Disabled) continue;
      if (!Array.isArray(st.Position) || st.Position.length !== 3) continue;
      if (!st.Position.every(Number.isFinite)) continue;
      const terr = st.TerritoryId || s.TerritoryId || 0;
      if (!terr || terr === 1 || terr > 65535) continue;
      const spot = [terr, r2(st.Position[0]), r2(st.Position[1]), r2(st.Position[2]), st.DataId || 0];
      const dedupe = `${terr}:${spot[1]}:${spot[2]}:${spot[3]}`;
      if (seen.has(dedupe)) {
        const idx = seen.get(dedupe);
        if (!list[idx][4] && spot[4]) list[idx] = spot;
        continue;
      }
      seen.set(dedupe, list.length);
      list.push(spot);
    }
    if (list.length === 0) continue;
    const key = `${qid}:${s.Sequence}`;
    if (out[key]) {
      // 同任务同序列多条记录（少见）：合并去重
      for (const sp of list) {
        const d = `${sp[0]}:${sp[1]}:${sp[2]}:${sp[3]}`;
        if (!out[key].some(x => `${x[0]}:${x[1]}:${x[2]}:${x[3]}` === d)) out[key].push(sp);
      }
    } else {
      out[key] = list;
    }
  }
}

const sorted = {};
for (const k of Object.keys(out).sort((a, b) => {
  const [qa, sa] = a.split(':').map(Number), [qb, sb] = b.split(':').map(Number);
  return qa - qb || sa - sb;
})) {
  sorted[k] = out[k];
  entries++;
  spots += out[k].length;
}

fs.mkdirSync(path.dirname(outFile), { recursive: true });
fs.writeFileSync(outFile, JSON.stringify(sorted));
console.log(`files=${files} entries=${entries} spots=${spots} size=${(fs.statSync(outFile).size / 1024).toFixed(0)} KB`);
