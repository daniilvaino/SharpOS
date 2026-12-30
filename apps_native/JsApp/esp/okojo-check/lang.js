// Okojo update check, part 2: iterators, classes, calls, objects, the rest.
const F = []; let N = 0;
function t(f, m) { N++; try { if (!f()) F.push(m); } catch (e) { F.push(m + "(threw " + e.message + ")"); } }

// iterators (4fd39b1, 42fc9ab, c937b3d, fa2a498)
let closed = 0;
function* g3() { try { yield 1; yield 2; yield 3; } finally { closed++; } }
t(() => { for (const v of g3()) { if (v === 2) break; } return closed === 1; }, "break-closes");
t(() => { let [a1] = g3(); return a1 === 1 && closed === 2; }, "destructure-closes");
t(() => { function* inner() { let x = yield 1; return x * 2; } function* outer() { let r = yield* inner(); yield r; } let it = outer(); return it.next().value === 1 && it.next(21).value === 42 && it.next().done; }, "delegate-result");
t(() => { let calls = 0; let bad = { [Symbol.iterator]() { return { next() { throw new Error("boom"); }, return() { calls++; return {}; } }; } }; try { [...bad]; } catch (e) { return e.message === "boom" && calls === 0; } return false; }, "spread-error-no-close");
t(() => { let ks = []; for (const [k, v] of new Map([[1, "a"], [2, "b"]])) ks.push(k + v); return ks.join() === "1a,2b"; }, "map-iter");
t(() => [...new Set([1, 1, 2])].length === 2, "set-iter");
t(() => { let gen = (function* () { let i = 0; while (true) yield i++; })(); let a = []; for (const v of gen) { if (v > 4) break; a.push(v); } return a.join() === "0,1,2,3,4"; }, "infinite-gen");
t(() => Array.from({ length: 3 }, (_, i) => i * i).join() === "0,1,4", "array-from");
t(() => { function* g() { const x = yield 1; const y = yield x + 1; return y * 2; } let it = g(); it.next(); let b = it.next(5).value; let c = it.next(7); return b === 6 && c.value === 14 && c.done; }, "generator-resume");
t(() => { let log = []; let it = { [Symbol.iterator]() { let i = 0; return { next() { return { value: i, done: i++ > 2 }; }, return() { log.push("r"); return {}; } }; } }; for (const v of it) { if (v === 1) break; } return log.join() === "r"; }, "custom-return");

// classes, super, fields (029c564, d3bce46, 94047d9, c937b3d)
class B { constructor() { this.b = 1; } who() { return "B"; } static s() { return "sB"; } get g() { return this.b; } }
class C extends B { f = this.b + 1; #p = 7; static k = 3; constructor() { super(); this.c = 2; } who() { return "C" + super.who(); } get g() { return super.g * 10; } p() { return this.#p; } static s() { return "sC" + super.s(); } }
t(() => { let o = new C(); return o.f === 2 && o.c === 2; }, "fields");
t(() => new C().who() === "CB", "super-method");
t(() => new C().g === 10, "super-getter");
t(() => new C().p() === 7, "private");
t(() => C.s() === "sCsB" && C.k === 3, "static-super");
t(() => { let obj = { __proto__: { h() { return "P"; } }, h() { return "O" + super.h(); } }; return obj.h() === "OP"; }, "object-super");
t(() => { let fns = []; class D { x = fns.push(() => this); } let d = new D(); return fns[0]() === d; }, "field-capture-this");
t(() => { let v = 10; class D { a = v; b = () => this.a + v; } v = 20; let d = new D(); return d.a === 20 && d.b() === 40; }, "field-capture-outer");
t(() => { let key = "dyn"; let q = { [key]: function () {} }; return q.dyn.name === "dyn"; }, "computed-name");
t(() => { class E { ["m" + 1]() { return 1; } } return new E().m1() === 1; }, "computed-method");
t(() => { function f(a, b = a + 1, c = () => a + b) { return c(); } return f(1) === 3; }, "default-param-env");
t(() => { function f(a, b = () => a) { var a = 5; return [a, b()]; } let r = f(1); return r[0] === 5 && r[1] === 1; }, "default-param-scope");
t(() => { class F { static #c = 0; static inc() { return ++F.#c; } } F.inc(); return F.inc() === 2; }, "static-private");
t(() => { class P { m() { return "P"; } } class Q extends P { m() { const f = () => super.m(); return f() + "Q"; } } return new Q().m() === "PQ"; }, "arrow-super");
t(() => { class P { m() { return 1; } } class Q extends P { m() { return super.m() + 1; } } let q = new Q(); Object.setPrototypeOf(Q.prototype, { m() { return 10; } }); return q.m() === 11; }, "live-super-base");
t(() => { class A { constructor() { return { x: 1 }; } } class B2 extends A { y = 2; } let b = new B2(); return b.x === 1 && b.y === 2; }, "derived-return-override");

// calls and arguments (01f3582, 983688a, b1cd195, 128325d)
t(() => { function f() { arguments[0] = 9; return arguments[0] + arguments.length; } return f(1, 2) === 11; }, "arguments");
t(() => { function g(a) { a = 5; return arguments[0]; } return g(1) === 5; }, "arguments-mapped");
t(() => { function h(a) { "use strict"; a = 5; return arguments[0]; } return h(1) === 1; }, "arguments-unmapped");
t(() => { function f() { return arguments; } let a = f(1, 2); a[0] = 7; return Object.keys(a).join() === "0,1" && a[0] === 7 && !Array.isArray(a); }, "arguments-own");
t(() => { function r(...x) { return x.length; } return r(...[1, 2, 3], 4) === 4; }, "rest-spread");
t(() => Math.max.apply(null, [1, 5, 3]) === 5, "apply");
t(() => (function (a, b) { return this.k + a + b; }).bind({ k: 1 }, 2)(3) === 6, "bind");
t(() => { let x = null, z = 0; return (x ?? 7) === 7 && x?.y === undefined && (z ?? 7) === 0 && (z || 7) === 7; }, "nullish");
t(() => { let u; let o = { a: { b: null } }; return o.a.b?.c === undefined && o.a?.b === null && u?.[0] === undefined; }, "optional-chain");
t(() => { let x; x ??= 3; let y = 0; y ||= 4; let z = 1; z &&= 5; return x === 3 && y === 4 && z === 5; }, "logical-assign");
t(() => { let i = 1; i++; i += 2; i *= 3; i -= 1; return i === 11; }, "fused-update");
t(() => { let u = 5; let up = () => u++; up(); return u === 6; }, "closure-update");
t(() => { function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } return fib(20) === 6765; }, "fib");
t(() => { let s = 0; for (let i = 0; i < 10; i++) { let j = i; s += (() => j)(); } return s === 45; }, "per-iteration-binding");

// objects: inline slots, named and integer lookups (142fe8b, f58a373, ef57230, c501724)
t(() => { let o = {}; for (let j = 0; j < 20; j++) o["p" + j] = j; return Object.keys(o).length === 20 && o.p19 === 19; }, "many-props");
t(() => { let o = { a: 1, b: 2, c: 3 }; delete o.b; o.d = 4; return Object.keys(o).join() === "a,c,d" && !("b" in o); }, "delete-add");
t(() => { let o = { a: 1 }; for (let i = 0; i < 12; i++) o["x" + i] = i; o.a = 9; return o.a === 9 && o.x11 === 11 && Object.keys(o).length === 13; }, "grow-past-inline");
t(() => { let ar = { 0: "a", 1: "b", x: 1 }; return ar[0] === "a" && ar["1"] === "b"; }, "int-keys");
t(() => Object.keys({ b: 1, a: 2, 1: 3, 0: 4 }).join() === "0,1,b,a", "key-order");
t(() => { let fr = Object.freeze({ a: 1 }); fr.a = 2; return fr.a === 1 && Object.isFrozen(fr); }, "freeze");
t(() => { let gs = { get v() { return 3; }, set v(n) { this._v = n; } }; gs.v = 4; return gs.v === 3 && gs._v === 4; }, "accessors");
t(() => { let ch = Object.create({ pv: 1 }); let r1 = ch.pv; Object.setPrototypeOf(ch, { pv: 2 }); return r1 === 1 && ch.pv === 2; }, "proto-change");
t(() => { let o = {}; Object.defineProperty(o, "x", { value: 1, enumerable: false }); return o.x === 1 && Object.keys(o).length === 0; }, "defineProperty");
t(() => { let o = { a: 1 }; let calls = 0; Object.defineProperty(o, "b", { get() { calls++; delete this.a; return 2; }, configurable: true }); let s = 0; for (let i = 0; i < 3; i++) s += o.b; return s === 6 && calls === 3 && !("a" in o); }, "getter-reshapes");
t(() => { let protos = { x: 1 }; let objs = []; for (let i = 0; i < 5; i++) { let o = Object.create(protos); o.y = i; objs.push(o); } protos.x = 2; return objs.every(o => o.x === 2); }, "proto-lookup-cache");
t(() => { let o = [10, 20, 30]; let s = 0; for (let i = 0; i < o.length; i++) s += o[i]; return s === 60 && "abc"[1] === "b"; }, "indexed");
t(() => { let o = { ...{ a: 1, b: 2 }, c: 3 }; let { a, ...rest } = o; return a === 1 && Object.keys(rest).join() === "b,c"; }, "object-spread-rest");

// misc
t(() => JSON.stringify({ a: [1, { b: "x" }], c: null, d: -0 }) === '{"a":[1,{"b":"x"}],"c":null,"d":0}', "json-stringify");
t(() => JSON.parse('[1,2,{"k":true}]')[2].k === true, "json-parse");
t(() => 10n ** 20n === 100000000000000000000n, "bigint");
t(() => new Proxy({}, { get: (o, k) => k + "!" }).x === "x!", "proxy");
t(() => new Date(Date.UTC(2026, 11, 30)).toISOString() === "2026-12-30T00:00:00.000Z", "date");
t(() => new Intl.NumberFormat("en-US").format(1234567.891) === "1,234,567.891", "intl");
t(() => { let w = new WeakMap(); let k = {}; w.set(k, 1); return w.get(k) === 1; }, "weakmap");
t(() => Array.from(new Uint8Array([1, 2, 255])).join() === "1,2,255" && new Float64Array([1.5])[0] === 1.5, "typed-arrays");
t(() => { let fin = 0; try { try { throw 1; } finally { fin = 1; } } catch (e) { return e === 1 && fin === 1; } }, "try-finally");
t(() => { let r = []; outer: for (let i = 0; i < 3; i++) { for (let j = 0; j < 3; j++) { if (j === 1) continue outer; r.push(i + "" + j); } } return r.join() === "00,10,20"; }, "labels");

let log = [];
Promise.resolve(1).then(v => log.push("p" + v));
(async () => { await null; log.push("a"); })();
Promise.all([1, 2]).then(() => console.log(log.join() === "p1,a" ? "ok promises" : "FAIL promises: " + log.join()));

if (F.length) { console.log("FAIL lang " + F.length + "/" + N + ": " + F.join(", ")); throw new Error("lang failed"); }
console.log("ok lang " + N + "/" + N);
