import test from "node:test";
import assert from "node:assert/strict";
import { DEFAULT_FILTERS, filtersFromUrl, hasDefaultFilters, parseDealScoreMin, queryFilters } from "./wishlist-filters.ts";

test("filtersFromUrl lee Deal Score y las fuentes multiselect válidas sin duplicados", () => {
  const params = new URLSearchParams("dealScoreMin=7.5&sources=keyshop&sources=steam&sources=keyshop&sources=otra");
  const filters = filtersFromUrl(params);
  assert.equal(filters.dealScoreMin, "7.5");
  assert.deepEqual(filters.sources, ["keyshop", "steam"]);
  assert.equal(hasDefaultFilters(filters), false);
});

test("dealScoreMin descarta valores fuera de rango o no numéricos", () => {
  assert.equal(parseDealScoreMin("11"), "");
  assert.equal(parseDealScoreMin("-1"), "");
  assert.equal(parseDealScoreMin("abc"), "");
  assert.equal(parseDealScoreMin(""), "");
  assert.equal(parseDealScoreMin("4.26"), "4.3");
  assert.equal(parseDealScoreMin("9.999"), "10");
  assert.equal(parseDealScoreMin("10.05"), "");
  assert.equal(parseDealScoreMin("+7"), "7");
  assert.equal(filtersFromUrl(new URLSearchParams("dealScoreMin=99")).dealScoreMin, "");
});

test("queryFilters traduce los filtros nuevos", () => {
  const query = queryFilters({ ...DEFAULT_FILTERS, dealScoreMin: "6", sources: ["official", "steam"] });
  assert.equal(query.dealScoreMin, 6);
  assert.deepEqual(query.sources, ["official", "steam"]);
});

test("URL vacía es el estado por defecto", () => {
  const filters = filtersFromUrl(new URLSearchParams());
  assert.deepEqual(filters, DEFAULT_FILTERS);
  assert.equal(hasDefaultFilters(filters), true);
  assert.equal(queryFilters(filters).dealScoreMin, undefined);
  assert.equal(queryFilters(filters).sources, undefined);
});
