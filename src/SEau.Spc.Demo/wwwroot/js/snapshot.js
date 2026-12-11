// 스냅샷 JSON 은 브라우저 JS 엔진으로 읽는다 (.NET WASM 인터프리터보다 수십 배 빠르다).
// .NET 은 열 단위 배열로 한꺼번에 받아 간다: 숫자·불리언 → Float64Array (null = NaN), 문자열 → 사전 + 코드 배열 (null = -1).
let snap = null;

export async function load(url) {
    const res = await fetch(url);
    if (!res.ok) throw new Error(`Snapshot download failed: ${res.status}`);
    snap = await res.json();
    return snap.exportedAt;
}

export function release() { snap = null; }

function table(name) { return snap.tables[name]; }

export function rowCount(name) { const t = table(name); return t ? t.rows.length : 0; }

export function numbers(name, column) {
    const t = table(name);
    const n = t ? t.rows.length : 0;
    const out = new Float64Array(n);
    const idx = t ? t.columns.indexOf(column) : -1;
    for (let i = 0; i < n; i++) {
        const v = idx < 0 ? null : t.rows[i][idx];
        out[i] = v === null || v === undefined ? NaN : (v === true ? 1 : v === false ? 0 : Number(v));
    }
    return out;
}

const dicts = new Map();

export function stringCodes(name, column) {
    const t = table(name);
    const n = t ? t.rows.length : 0;
    const out = new Int32Array(n);
    const idx = t ? t.columns.indexOf(column) : -1;
    const seen = new Map();
    const dict = [];
    for (let i = 0; i < n; i++) {
        const v = idx < 0 ? null : t.rows[i][idx];
        if (v === null || v === undefined) { out[i] = -1; continue; }
        const s = String(v);
        let code = seen.get(s);
        if (code === undefined) { code = dict.length; dict.push(s); seen.set(s, code); }
        out[i] = code;
    }
    dicts.set(name + "|" + column, dict);
    return out;
}

/** stringCodes 직후에 부른다 */
export function stringDict(name, column) {
    const key = name + "|" + column;
    const d = dicts.get(key) || [];
    dicts.delete(key);
    return d;
}
