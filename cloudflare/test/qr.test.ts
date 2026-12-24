import { describe, expect, it } from "vitest";
import { qrMatrix } from "../src/qr";

/** The three finder squares: dark 7×7 border, light ring, dark 3×3 center. */
function hasFinder(rows: string[], left: number, top: number): boolean {
  for (let y = 0; y < 7; y++) {
    for (let x = 0; x < 7; x++) {
      const distance = Math.max(Math.abs(x - 3), Math.abs(y - 3));
      if ((rows[top + y]![left + x] === "1") !== (distance !== 2)) return false;
    }
  }
  return true;
}

describe("QR code", () => {
  it("picks the smallest size and draws the fixed patterns", () => {
    const uri = "otpauth://totp/Deskfly%3Acomercial%40ajptech.com.br?secret=ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&issuer=Deskfly&algorithm=SHA1&digits=6&period=30";
    const rows = qrMatrix(uri);
    // 140 bytes at level M fit in version 8: 8 × 4 + 17 modules per side.
    expect(rows).toHaveLength(49);
    expect(rows.every((row) => row.length === 49 && /^[01]+$/.test(row))).toBe(true);
    const size = rows.length;
    expect(hasFinder(rows, 0, 0) && hasFinder(rows, size - 7, 0) && hasFinder(rows, 0, size - 7)).toBe(true);
    // Timing pattern and the module that is always dark.
    expect(rows[6]!.slice(8, size - 8)).toMatch(/^(10)+1$/);
    expect(rows[size - 8]![8]).toBe("1");
    expect(qrMatrix("A")).toHaveLength(21);
  });

  it("refuses text too long", () => {
    expect(() => qrMatrix("x".repeat(500))).toThrow();
  });
});
