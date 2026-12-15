import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const read = (path) => readFile(new URL(path, import.meta.url), "utf8");

test("IGDB manual search requests 20 per page plus one probe row with offset", async () => {
  const service = await read("../../Deals.BusinessLogic/Services/ManualSearchService.cs");
  assert.match(service, /private const int SearchPageSize = 20;/);
  assert.match(service, /limit \{SearchPageSize \+ 1\}; offset \{offset\};/);
  assert.match(service, /var offset = \(currentPage - 1\) \* SearchPageSize;/);
  assert.match(service, /var hasMore = games.Count > SearchPageSize;/);
  assert.match(service, /\.Take\(SearchPageSize\)/);
});

test("the enrich endpoint and BFF forward the page parameter", async () => {
  const controller = await read("../../Deals.API/Controllers/LibraryController.cs");
  assert.match(controller, /\[FromQuery\] int page = 1/);
  assert.match(controller, /if \(page < 1\) throw new ArgumentException\("page must be positive"/);
  const bff = await read("../app/api/bff/library/manual/enrich/route.ts");
  assert.match(bff, /enrich\?title=\$\{encodeURIComponent\(title\)\}&page=\$\{page\}/);
});
