// Okojo timings: [jsbench] <name> <ms>; the value after each is a checksum.
function b(n, f) { let t0 = Date.now(); let r = f(); console.log("[jsbench] " + n + " " + (Date.now() - t0) + " ms (" + r + ")"); }
let total = Date.now();
b("loop", () => { let s = 0; for (let i = 0; i < 3000000; i++) s = (s + i * 3) % 1000003; return s; });
b("fib27", () => { function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } return fib(27); });
b("array-push-pop", () => { let a = []; for (let i = 0; i < 300000; i++) a.push(i ^ 1234); let s = 0; while (a.length) s += a.pop(); return s; });
b("sort", () => { let a = []; for (let i = 0; i < 50000; i++) a.push((i * 7919) % 50021); a.sort((x, y) => x - y); return a[100]; });
b("objects", () => { let s = 0; for (let i = 0; i < 200000; i++) { let o = { x: i, y: i + 1, z: i + 2 }; s += o.x + o.y + o.z; } return s; });
b("props", () => { let o = { a: 1, b: 2, c: 3, d: 4 }; let s = 0; for (let i = 0; i < 1000000; i++) { s += o.a + o.d; o.b = i; } return s; });
b("strings", () => { let a = []; for (let i = 0; i < 100000; i++) a.push("k" + i + "v"); return a.join("").length; });
b("numfmt", () => { let n = 0; for (let i = 0; i < 100000; i++) n += String(i * 1.5).length + (i / 7).toFixed(3).length; return n; });
b("regexp", () => { let c = 0; for (let i = 0; i < 20000; i++) { if (/^k(\d+)v$/.test("k" + i + "v")) c++; } return c; });
b("closures", () => { let fs = []; for (let i = 0; i < 100000; i++) fs.push(() => i); let s = 0; for (const f of fs) s += f(); return s; });
b("classes", () => { class P { constructor(x) { this.x = x; } get d() { return this.x * 2; } } class Q extends P { constructor(x) { super(x); this.y = 1; } } let s = 0; for (let i = 0; i < 100000; i++) { s += new Q(i).d; } return s; });
b("iterators", () => { let s = 0; const m = new Map(); for (let i = 0; i < 20000; i++) m.set(i, i); for (let k = 0; k < 5; k++) for (const [a, v] of m) s += v; return s; });
console.log("[jsbench] total " + (Date.now() - total) + " ms");
