// Values of the number formatting paths (Okojo NumberPrecisionFormatting over UInt128).
const xs = [
    [123.456, "toFixed", 2], [1.005, "toFixed", 2], [1.45, "toFixed", 1], [2.5, "toFixed", 0],
    [0.000001, "toFixed", 7], [123.456, "toFixed", 10], [1.23e-10, "toFixed", 20],
    [2 ** 60, "toFixed", 3], [1e20, "toFixed", 2], [0.5, "toFixed", 0], [1, "toFixed", 2], [12, "toFixed", 0],
    [1234.5678, "toPrecision", 6], [0.000001234, "toExponential", 2], [123.456, "toPrecision", 2], [5, "toExponential", 3],
];
for (const [v, m, d] of xs) console.log(m + "(" + v + ", " + d + ") = " + v[m](d));
