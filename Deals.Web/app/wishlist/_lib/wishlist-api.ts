import { parseApiError } from "@/lib/bff/client-session";
import { csrfFetch } from "@/lib/security/csrf-client";
import {
  normalizeWishlistAcquireResponse,
  normalizeWishlistCategory,
  normalizeWishlistPackagePreview,
  normalizeWishlistPreferencesResponse,
  normalizeWishlistResponse,
  normalizeWishlistSyncResponse,
  type WishlistAcquireBody,
  type WishlistAcquireResult,
  type WishlistPackagePreview,
  type WishlistResponse,
  type WishlistSyncResponse,
  type WishlistCategory
} from "./wishlist-contract";

const INVALID_RESPONSE = "El servidor devolvió una wishlist inválida";

export async function createWishlistCategory(name: string): Promise<WishlistCategory> {
  const response = await csrfFetch("/api/bff/wishlist/categories", { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ name }), cache: "no-store" });
  if (!response.ok) throw await parseApiError(response, "No se pudo crear la categoría");
  const category = normalizeWishlistCategory(await response.json());
  if (category === null) throw new Error("El servidor devolvió una categoría inválida");
  return category;
}

export async function renameWishlistCategory(categoryId: number, name: string): Promise<void> {
  const response = await csrfFetch(`/api/bff/wishlist/categories/${categoryId}`, { method: "PATCH", headers: { "content-type": "application/json" }, body: JSON.stringify({ name }), cache: "no-store" });
  if (!response.ok) throw await parseApiError(response, "No se pudo renombrar la categoría");
}

export async function deleteWishlistCategory(categoryId: number): Promise<void> {
  const response = await csrfFetch(`/api/bff/wishlist/categories/${categoryId}`, { method: "DELETE", cache: "no-store" });
  if (!response.ok) throw await parseApiError(response, "No se pudo eliminar la categoría");
}

export async function replaceWishlistItemCategories(appId: number, categoryIds: readonly number[]): Promise<void> {
  const response = await csrfFetch(`/api/bff/wishlist/items/${appId}/categories`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ categoryIds }), cache: "no-store" });
  if (!response.ok) throw await parseApiError(response, "No se pudieron guardar las categorías");
}

// Alta desde la wishlist (L4). El cuerpo sale ya validado por `validateAcquisitionForm`; aquí solo se
// envía y se normaliza la respuesta. El servidor decide el outcome y si la fila quedó descartada, y eso
// es lo que se devuelve: el cliente nunca deduce el resultado del `removeFromWishlist` que mandó.
export async function acquireWishlistItem(appId: number, body: WishlistAcquireBody): Promise<WishlistAcquireResult> {
  const response = await csrfFetch(`/api/bff/wishlist/items/${appId}/acquire`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify(body),
    cache: "no-store"
  });
  if (!response.ok) throw await parseApiError(response, "No se pudo añadir el juego a la biblioteca");

  const result = normalizeWishlistAcquireResponse(await response.json());
  if (result === null) throw new Error("El servidor devolvió un resultado de alta inválido");
  return result;
}

export async function assignWishlistCategory(categoryId: number, appIds: readonly number[], replace = false): Promise<void> {
  const response = await csrfFetch(`/api/bff/wishlist/categories/${categoryId}`, { method: replace ? "PUT" : "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ appIds }), cache: "no-store" });
  if (!response.ok) throw await parseApiError(response, "No se pudo actualizar la categoría");
}

export async function removeWishlistCategoryItems(categoryId: number, appIds: readonly number[]): Promise<void> {
  const response = await csrfFetch(`/api/bff/wishlist/categories/${categoryId}/items`, { method: "DELETE", headers: { "content-type": "application/json" }, body: JSON.stringify({ appIds }), cache: "no-store" });
  if (!response.ok) throw await parseApiError(response, "No se pudieron quitar los juegos de la categoría");
}

export type WishlistQuery = {
  readonly page?: number;
  readonly pageSize?: number;
  readonly search?: string;
  readonly minPrice?: number;
  readonly maxPrice?: number;
  readonly owned?: "yes" | "no";
  readonly subscription?: "yes" | "no";
  readonly categoryIds?: readonly number[];
  readonly uncategorized?: boolean;
  readonly dealScoreMin?: number;
  readonly sources?: readonly ("steam" | "official" | "keyshop")[];
  readonly sort?: "priority" | "name" | "bestPrice" | "bestDiscount" | "officialDiscount" | "keyshopDiscount" | "officialPrice" | "keyshopPrice";
  readonly direction?: "asc" | "desc";
};

export function serializeWishlistQuery(query: WishlistQuery): URLSearchParams {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (value === undefined || value === "" || value === false) continue;
    if ((key === "categoryIds" || key === "sources") && Array.isArray(value)) {
      value.forEach((entry) => params.append(key, String(entry)));
    } else {
      params.set(key, String(value));
    }
  }
  return params;
}

export async function getWishlist(query: WishlistQuery = {}, signal?: AbortSignal): Promise<WishlistResponse> {
  const params = serializeWishlistQuery(query);
  const response = await fetch(`/api/bff/wishlist${params.size ? `?${params}` : ""}`, { cache: "no-store", signal });
  if (!response.ok) throw await parseApiError(response, "No se pudo cargar la wishlist");

  const wishlist = normalizeWishlistResponse(await response.json());
  if (wishlist === null) throw new Error(INVALID_RESPONSE);
  return wishlist;
}

export async function syncWishlist(signal?: AbortSignal): Promise<WishlistSyncResponse> {
  const response = await csrfFetch("/api/bff/wishlist/sync", { method: "POST", cache: "no-store", signal });
  if (!response.ok) throw await parseApiError(response, "No se pudo sincronizar la wishlist");

  const report = normalizeWishlistSyncResponse(await response.json());
  if (report === null) throw new Error("El servidor devolvió un reporte de sincronización inválido");
  return report;
}

// El preview del paquete es de solo lectura pero se pide por POST: la selección viaja en el cuerpo, no en
// la URL, y el servidor relee sus propios precios. El cliente nunca manda importes.
export async function previewWishlistPackage(appIds: readonly number[], signal?: AbortSignal): Promise<WishlistPackagePreview> {
  const response = await csrfFetch("/api/bff/wishlist/package-preview", {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ appIds }),
    cache: "no-store",
    signal
  });
  if (!response.ok) throw await parseApiError(response, "No se pudo calcular el paquete");

  const preview = normalizeWishlistPackagePreview(await response.json());
  if (preview === null) throw new Error("El servidor devolvió un cálculo de paquete inválido");
  return preview;
}

// Devuelve el umbral confirmado por el servidor, no el que se envió: el backend es la fuente de verdad.
export async function updateWishlistPreferences(minViableDiscountPercent: number): Promise<number> {
  const response = await csrfFetch("/api/bff/wishlist/preferences", {
    method: "PUT",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ minViableDiscountPercent }),
    cache: "no-store"
  });
  if (!response.ok) throw await parseApiError(response, "No se pudo guardar el descuento mínimo viable");

  const preferences = normalizeWishlistPreferencesResponse(await response.json());
  if (preferences === null) throw new Error("El servidor devolvió preferencias de wishlist inválidas");
  return preferences.minViableDiscountPercent;
}
