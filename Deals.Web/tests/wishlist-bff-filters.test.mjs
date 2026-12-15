import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const read = () => readFile(new URL("../app/api/bff/wishlist/route.ts", import.meta.url), "utf8");

test("the BFF forwards Deal Score and the multiselect sources to the API", async () => {
  const source = await read();
  const keys = source.slice(source.indexOf("for (const key of ["), source.indexOf("]) {"));
  assert.ok(keys.includes('"dealScoreMin"'));
  assert.match(source, /for \(const source of params\.getAll\("sources"\)\) upstreamUrl\.searchParams\.append\("sources", source\);/);
});
