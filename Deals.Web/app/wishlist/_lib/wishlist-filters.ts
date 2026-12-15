// Filtros de wishlist: borrador editable, lectura desde URL y traducción a la consulta del BFF.
// Módulo puro (sin React) para que `node --test` lo ejecute directo.
import type { WishlistQuery } from "./wishlist-api";

export const WISHLIST_SOURCES = ["keyshop", "official", "steam"] as const;
export type WishlistSource = (typeof WISHLIST_SOURCES)[number];
export type TriState = "all" | "yes" | "no";

export type WishlistFilters = {
  search: string;
  minPrice: string;
  maxPrice: string;
  dealScoreMin: string;
  sources: WishlistSource[];
  owned: TriState;
  subscription: TriState;
  categoryIds: number[];
  uncategorized: boolean;
};

export const DEFAULT_FILTERS: WishlistFilters = {
  search: "",
  minPrice: "",
  maxPrice: "",
  dealScoreMin: "",
  sources: [],
  owned: "all",
  subscription: "all",
  categoryIds: [],
  uncategorized: false
};

// Decimal acotado 0..10 con un decimal; cualquier otro texto se descarta.
export function parseDealScoreMin(raw: string | null): string {
  if (raw === null || raw.trim() === "") return "";
  const value = Number(raw);
  if (!Number.isFinite(value) || value < 0 || value > 10) return "";
  return String(Math.round(value * 10) / 10);
}

export function filtersFromUrl(params: Pick<URLSearchParams, "get" | "getAll">): WishlistFilters {
  // Number(null) is 0. Treating a missing URL parameter as zero silently applied a 0–0 MXN range.
  const number = (name: string) => {
    const raw = params.get(name);
    if (raw === null || raw === "") return "";
    const value = Number(raw);
    return Number.isSafeInteger(value) && value >= 0 ? String(value) : "";
  };
  const owned = params.get("owned");
  const subscription = params.get("subscription");
  return {
    search: (params.get("search") ?? "").slice(0, 100),
    minPrice: number("minPrice"),
    maxPrice: number("maxPrice"),
    dealScoreMin: parseDealScoreMin(params.get("dealScoreMin")),
    sources: [...new Set(params.getAll("sources"))].filter((value): value is WishlistSource =>
      (WISHLIST_SOURCES as readonly string[]).includes(value)
    ),
    owned: owned === "yes" || owned === "no" ? owned : "all",
    subscription: subscription === "yes" || subscription === "no" ? subscription : "all",
    categoryIds: [...new Set(params.getAll("categoryIds").map(Number).filter((id) => Number.isSafeInteger(id) && id > 0))].slice(0, 50),
    uncategorized: params.get("uncategorized") === "true"
  };
}

export function queryFilters(filters: WishlistFilters): Omit<WishlistQuery, "page" | "pageSize" | "sort" | "direction"> {
  const minPrice = filters.minPrice === "" ? undefined : Number(filters.minPrice);
  const maxPrice = filters.maxPrice === "" ? undefined : Number(filters.maxPrice);
  const dealScoreMin = filters.dealScoreMin === "" ? undefined : Number(filters.dealScoreMin);
  return {
    search: filters.search.trim() || undefined,
    minPrice,
    maxPrice,
    dealScoreMin,
    sources: filters.sources.length ? [...filters.sources] : undefined,
    owned: filters.owned === "all" ? undefined : filters.owned,
    subscription: filters.subscription === "all" ? undefined : filters.subscription,
    categoryIds: filters.categoryIds.length ? filters.categoryIds : undefined,
    uncategorized: filters.uncategorized || undefined
  };
}

export function hasDefaultFilters(filters: WishlistFilters) {
  return filters.search.trim() === "" &&
    filters.minPrice === "" &&
    filters.maxPrice === "" &&
    filters.dealScoreMin === "" &&
    filters.sources.length === 0 &&
    filters.owned === "all" &&
    filters.subscription === "all" &&
    filters.categoryIds.length === 0 &&
    !filters.uncategorized;
}
