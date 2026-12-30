// Okojo update check under --gc-stress: allocation-heavy paths, every result checked.
const F = []; let N = 0;
function t(f, m) { N++; try { if (!f()) F.push(m); } catch (e) { F.push(m + "(threw " + e.message + ")"); } }

let a = [];
for (let i = 0; i < 300; i++) a.push({ i, s: "v" + i, arr: [i, i + 1] });
t(() => { let s = 0; for (const o of a) s += o.arr[1]; return s === 45150; }, "objects");
t(() => a[299].s === "v299" && a[0].i === 0, "object-fields");
t(() => { let o = { a: 1 }; for (let i = 0; i < 12; i++) o["x" + i] = "s" + i; return o.x11 === "s11" && o.a === 1; }, "grow-past-inline");
t(() => { let s = ""; for (let i = 0; i < 200; i++) s += i; return s.length === 490; }, "concat");
t(() => { let p = []; for (let i = 0; i < 100; i++) p.push(`k${i}=` + i); return p[99] === "k99=99"; }, "affix");
t(() => (0.1 + 0.2).toString() === "0.30000000000000004" && (123.456).toFixed(2) === "123.46" && (2 ** 60).toFixed(1) === "1152921504606846976.0", "numbers");
t(() => { class A extends Array {} return A.from([1, 2, 3]).slice(1) instanceof A; }, "species");
t(() => { function* g() { yield* [1, 2, 3]; } return [...g()].join() === "1,2,3"; }, "generators");
t(() => "a1b22".replace(/\d+/g, x => "<" + x + ">") === "a<1>b<22>", "regexp");
t(() => { let m = new Map(); for (let i = 0; i < 100; i++) m.set("k" + i, { v: i }); return m.get("k77").v === 77; }, "map");
t(() => JSON.parse(JSON.stringify(a.slice(0, 50)))[49].arr[0] === 49, "json");
t(() => { class B { x = 1; #y = 2; y() { return this.#y; } } class C extends B { z = super.y(); } return new C().z === 2; }, "classes");
t(() => { let r = []; for (let i = 0; i < 60; i++) { r.push([i, { k: "x" + i }]); if (r.length > 20) r.shift(); } return r[19][1].k === "x59"; }, "shift-window");
t(() => { let fs = []; for (let i = 0; i < 200; i++) fs.push(() => i * 2); let s = 0; for (const f of fs) s += f(); return s === 39800; }, "closures");
t(() => { function f() { return arguments; } let x = []; for (let i = 0; i < 50; i++) x.push(f(i, "s" + i)); return x[49][1] === "s49"; }, "arguments");

if (F.length) { console.log("FAIL stress " + F.length + "/" + N + ": " + F.join(", ")); throw new Error("stress failed"); }
console.log("ok stress " + N + "/" + N);
