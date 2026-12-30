// Okojo update check, part 1: the areas the 478ec2d..f417329 commits touch.
const F = []; let N = 0;
function t(f, m) { N++; try { if (!f()) F.push(m); } catch (e) { F.push(m + "(threw " + e.message + ")"); } }

// signed zero in integer multiplication (f72c7aa)
t(() => Object.is(-0 * 5, -0), "mul-negzero-lit");
t(() => { let a = 0, b = -1; return Object.is(a * b, -0); }, "mul-negzero-var");
t(() => { let c = -3, d = 0; return Object.is(c * d, -0); }, "mul-negzero-var2");
t(() => Object.is(0 * 0, 0), "mul-zero");
t(() => 2147483647 * 2 === 4294967294, "mul-overflow");
t(() => Object.is(Math.round(-0.4), -0), "round-negzero");
t(() => 1 / (-0) === -Infinity, "div-negzero");

// slice: species and inherited elements (d552308)
t(() => { class A extends Array {} return A.from([1, 2, 3]).slice(1) instanceof A; }, "slice-species");
t(() => { var h = [1, , 3]; Array.prototype[1] = 9; let r = h.slice(0)[1] === 9; delete Array.prototype[1]; return r; }, "slice-inherited");
t(() => !(1 in [1, , 3].slice(0)), "slice-hole");
t(() => [1, 2, 3, 4, 5].slice(-2).join() === "4,5", "slice-neg");
t(() => Array.prototype.slice.call({ length: 3, 0: "a", 2: "c" }).length === 3, "slice-arraylike");

// arrays: dense append, push, pop, literals (0138251, 0b3e08a, 142fe8b)
t(() => { let a = []; for (let i = 0; i < 1000; i++) a.push(i); let s = 0; while (a.length) s += a.pop(); return s === 499500 && a.pop() === undefined; }, "push-pop");
t(() => { let a = []; a[5] = 1; a.push(2, 3); return a.length === 8 && !(0 in a); }, "sparse-push");
t(() => { let r = []; for (let i = 0; i < 3; i++) { let x = [1, 2, 3]; x[0] = i; r.push(x); } return r[0][0] === 0 && r[1][0] === 1 && r[2][1] === 2; }, "literal-fresh-loop");
t(() => { function f() { return [1, [2, 3]]; } let p = f(), q = f(); p[1][0] = 9; return q[1][0] === 2 && p !== q; }, "literal-fresh-call");
t(() => { function f() { return { a: 1, b: [1] }; } let p = f(), q = f(); p.b.push(2); p.a = 5; return q.a === 1 && q.b.length === 1; }, "objliteral-fresh");
t(() => [3, 1, 2].sort().join() === "1,2,3", "sort");
t(() => [1, 2, 3].map(v => v * 2).filter(v => v > 2).reduce((x, y) => x + y) === 10, "map-filter-reduce");
t(() => [[1, 2], [3]].flat().length === 3 && [0, 1, 2].at(-1) === 2, "flat-at");
t(() => { let a = [1, 2, 3]; a.length = 1; a.push(7); return a.join() === "1,7"; }, "truncate-push");
t(() => { let a = Object.freeze([1]); try { a.push(2); return false; } catch (e) { return e instanceof TypeError; } }, "frozen-push");

// numbers: formatting and rounding (fad2524, 772dba5)
t(() => (0.1 + 0.2).toString() === "0.30000000000000004", "fmt-0.3");
t(() => (1e21).toString() === "1e+21" && String(1e20) === "100000000000000000000", "fmt-e21");
t(() => (123.456).toFixed(2) === "123.46", "toFixed");
t(() => (1.005).toFixed(2) === "1.00", "toFixed-1.005");
t(() => (1.45).toFixed(1) === "1.4" && (2.5).toFixed(0) === "3" && (-2.5).toFixed(0) === "-3", "toFixed-half");
t(() => (1e20).toFixed(2) === "100000000000000000000.00", "toFixed-1e20");
t(() => (0.000001).toFixed(7) === "0.0000010" && (123.456).toFixed(10) === "123.4560000000", "toFixed-digits");
t(() => (1.23e-10).toFixed(20) === "0.00000000012300000000", "toFixed-tiny");
t(() => (2 ** 60).toFixed(3) === "1152921504606846976.000" && (2 ** 70).toFixed(2) === "1.1805916207174113e+21", "toFixed-big");
t(() => (255).toString(16) === "ff" && (25).toString(2) === "11001", "radix");
t(() => (-0).toString() === "0" && String(-42) === "-42", "negzero-str");
t(() => String(1 / 3) === "0.3333333333333333" && String(5e-7) === "5e-7", "shortest");
t(() => String(2 ** 53) === "9007199254740992" && String(123456789012) === "123456789012", "integral");
t(() => (1234.5678).toPrecision(6) === "1234.57" && (0.000001234).toExponential(2) === "1.23e-6", "precision");
t(() => String(Number.MIN_VALUE) === "5e-324" && String(1.7976931348623157e308) === "1.7976931348623157e+308", "extremes");
t(() => String(4.35) === "4.35" && 1.5 + "" === "1.5" && 10 + "px" === "10px", "concat-num");
t(() => Number("0x1f") === 31 && parseFloat("3.5e2x") === 350, "parse");

// strings: concatenation and literal affixes (6220f93, 772dba5)
t(() => { let s = ""; for (let i = 0; i < 500; i++) s += "ab"; return s.length === 1000; }, "concat-loop");
t(() => { let n = 5; return `x${n}y` === "x5y" && "a" + 1 + "b" === "a1b"; }, "template");
t(() => { let p = []; for (let i = 0; i < 3; i++) p.push(`k${i}=` + i); return p.join("&") === "k0=0&k1=1&k2=2"; }, "affix-loop");
t(() => { let x = "mid"; return "pre-" + x + "-post" === "pre-mid-post" && "pre-" + 7 + "-post" === "pre-7-post"; }, "affix");
t(() => "абв".toUpperCase() === "АБВ" && "\u{1F600}".length === 2 && [..."\u{1F600}"].length === 1, "unicode");
t(() => "aXbXc".replaceAll("X", "-") === "a-b-c" && "abc".padStart(5, "*") === "**abc", "methods");

// regexp: reused patterns, impossible searches (ea84c06)
t(() => { let c = 0; for (let i = 0; i < 50; i++) if (/^a+b$/.test("aaab")) c++; return c === 50; }, "re-reuse");
t(() => { let g = /o/g, k = 0; while (g.exec("foo boo")) k++; return k === 4; }, "re-global");
t(() => { let m = "2026-12-30".match(/(?<y>\d{4})-(?<m>\d{2})-(\d{2})/); return m.groups.y === "2026" && m[3] === "30"; }, "re-groups");
t(() => "a1b22c333".replace(/\d+/g, x => x.length) === "a1b2c3", "re-replace-fn");
t(() => { let y = /b/y; y.lastIndex = 1; return y.test("abc") && !y.test("abc"); }, "re-sticky");
t(() => !/xyz/.test("abcabcabc") && !/^b/.test("abc") && /c$/.test("abc"), "re-impossible");
t(() => /(?<=\$)\d+/.exec("cost $42")[0] === "42" && /a.c/s.test("a\nc"), "re-lookbehind-dotall");
t(() => /^.$/u.test("\u{1F600}") && [..."a1b2".matchAll(/\d/g)].length === 2, "re-unicode-matchAll");

if (F.length) { console.log("FAIL core " + F.length + "/" + N + ": " + F.join(", ")); throw new Error("core failed"); }
console.log("ok core " + N + "/" + N);
