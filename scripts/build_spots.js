// 从 Questionable 的 QuestPaths JSON 生成 QuestNav 的 spots.json（仅“区域型/指定地点”目标）。
//
// 用法: node build_spots.js <QuestPaths 目录> <area-keys.json> <输出 spots.json>
//
// area-keys.json 由 tools/LuminaProbe 从游戏数据导出：它只包含任务目标为“区域圈”
// （Quest.TodoParams → ToDoLocation Level 行 Type=51 且半径 >= 20）的 <QuestId>:<Sequence>。
// 普通目标（对话 NPC、拾取物等）有确定的游戏坐标，运行时直接使用游戏 HUD 标记，不需要这里的数据。
// 对于区域型目标，从对应 Questionable 序列中取出落在区域圈内的步骤坐标作为精确点位；
// 多步骤/多区域序列会保留落在圈内的全部候选点，运行时按当前 HUD 区域圈筛选、就近选择。
const fs = require('fs'), path = require('path');
const root = process.argv[2], areaFile = process.argv[3], outFile = process.argv[4];
if (!root || !areaFile || !outFile) {
  console.error('usage: node build_spots.js <QuestPathsDir> <area-keys.json> <out.json>');
  process.exit(1);
}

// 与“位置”无关的交互步骤，不参与精确点位
const SKIP_TYPES = new Set([
  'AcceptQuest', 'CompleteQuest', 'Duty', 'SinglePlayerDuty', 'Instruction',
  'EquipItem', 'UnequipItem', 'EquipRecommended', 'StatusOff',
  'UpdateGearset', 'CreateGearset', 'SwitchClass', 'CleanUpOtherQuests',
]);

// 例外：CompleteQuest / SinglePlayerDuty 往往带有真实的完成点/入口坐标。
// 区域型序列若按 SKIP_TYPES 过滤后一个点都不剩（例如整个序列只有 CompleteQuest 一步），
// 就放宽一次把这类步骤也算进来，避免整个 Sequence 从 spots 表里消失。
const FALLBACK_TYPES = new Set(['CompleteQuest', 'SinglePlayerDuty']);

function walk(d, out = []) {
  for (const e of fs.readdirSync(d, { withFileTypes: true })) {
    const p = path.join(d, e.name);
    if (e.isDirectory()) walk(p, out); else if (e.name.toLowerCase().endsWith('.json')) out.push(p);
  }
  return out;
}
const r2 = v => Math.round(v * 100) / 100;

const areaData = JSON.parse(fs.readFileSync(areaFile, 'utf8').replace(/^\uFEFF/, ''));
const areas = areaData.areas || {};
const territoryMap = areaData.territories || {};

// 按任务 ID 索引 QuestPaths 文件
const questFile = new Map();
for (const f of walk(root)) {
  const base = path.basename(f);
  const m = base.match(/^(\d+)[_\-\s]/) || base.match(/^(\d+)\.json$/i);
  if (!m) continue;
  const qid = parseInt(m[1], 10);
  if (qid > 0 && qid <= 65535) questFile.set(qid, f);
}

const out = {};
let matchedKeys = 0, entries = 0, spots = 0, noFile = 0, noSeq = 0, noSpot = 0, fallbackKeys = 0;
for (const key of Object.keys(areas)) {
  const [qidS, seqS] = key.split(':');
  const qid = +qidS, seq = +seqS;
  const f = questFile.get(qid);
  if (!f) { noFile++; continue; }
  let j;
  try { j = JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '')); } catch { continue; }
  if (!Array.isArray(j.QuestSequence)) continue;
  const s = j.QuestSequence.find(x => x.Sequence === seq);
  if (!s || !Array.isArray(s.Steps)) { noSeq++; continue; }
  matchedKeys++;

  const circles = areas[key];
  const collect = allowFallback => {
    const list = [];
    const seen = new Map();
    for (const st of s.Steps) {
      if (st.Disabled) continue;
      const it = st.InteractionType;
      if (it && SKIP_TYPES.has(it)) {
        if (!allowFallback || !FALLBACK_TYPES.has(it)) continue;
      }
      if (!Array.isArray(st.Position) || st.Position.length !== 3) continue;
      if (!st.Position.every(Number.isFinite)) continue;
      const terr = st.TerritoryId || s.TerritoryId || 0;
      if (!terr || terr === 1 || terr > 65535) continue;
      const stepMap = territoryMap[terr];
      const hits = circles.some(c => {
        const [cTerr, cMap, cx, , cz, cr] = c;
        if (cTerr !== terr && !(stepMap && cMap === stepMap)) return false;
        return Math.hypot(st.Position[0] - cx, st.Position[2] - cz) <= cr + 5;
      });
      if (!hits) continue;
      const spot = [terr, r2(st.Position[0]), r2(st.Position[1]), r2(st.Position[2]), st.DataId || 0];
      const dedupe = `${terr}:${spot[1]}:${spot[2]}:${spot[3]}`;
      if (seen.has(dedupe)) {
        // 同一位置多个步骤（如 Instruction+Interact）：保留带 DataId 的
        const idx = seen.get(dedupe);
        if (!list[idx][4] && spot[4]) list[idx] = spot;
        continue;
      }
      seen.set(dedupe, list.length);
      list.push(spot);
    }
    return list;
  };

  let list = collect(false);
  if (list.length === 0) {
    list = collect(true);
    if (list.length > 0) fallbackKeys++;
  }
  if (list.length === 0) { noSpot++; continue; }
  out[key] = list;
  entries++;
  spots += list.length;
}

const sorted = {};
for (const k of Object.keys(out).sort((a, b) => {
  const [qa, sa] = a.split(':').map(Number), [qb, sb] = b.split(':').map(Number);
  return qa - qb || sa - sb;
})) sorted[k] = out[k];

fs.mkdirSync(path.dirname(outFile), { recursive: true });
fs.writeFileSync(outFile, JSON.stringify(sorted));
console.log(`area keys=${Object.keys(areas).length} matched=${matchedKeys} entries=${entries} spots=${spots} ` +
  `fallbackKeys=${fallbackKeys} noFile=${noFile} noSeq=${noSeq} noSpot=${noSpot} size=${(fs.statSync(outFile).size / 1024).toFixed(0)} KB`);
