"use client";

import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { memo, useCallback, useEffect, useId, useMemo, useRef, useState, type FormEvent, type ReactNode } from "react";
import { ArrowDown, ArrowUp, Gamepad2, RefreshCw, Search, SlidersHorizontal, X } from "lucide-react";
import { CatalogFreshnessPanel } from "@/app/discover/_components/freshness-panel";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { PriceFact, PriceValue, formatMinor } from "@/components/ui/price-value";
import { refreshSteamGame } from "@/app/steam/_lib/steam-api";
import { cn } from "@/lib/ui/cn";
import { ToastStack } from "@/components/feedback/toast-stack";
import { useToasts } from "@/components/feedback/use-toasts";
import { assignWishlistCategory, createWishlistCategory, getWishlist, previewWishlistPackage, removeWishlistCategoryItems, replaceWishlistItemCategories, serializeWishlistQuery, syncWishlist, updateWishlistPreferences, type WishlistQuery } from "./_lib/wishlist-api";
import { createWishlistSearchScheduler, withAppliedSearch } from "./_lib/wishlist-search";
import type { PaginationState, SortingState } from "@tanstack/react-table";
import { dealScore, discountPercent, wishlistWinner } from "./_lib/wishlist-metrics";
import { observedAtBadge, observedAtLabel, advanceObservedAtClock, OBSERVED_AT_CLOCK_TICK_MS, OBSERVED_AT_FRESH_HOURS } from "./_lib/wishlist-observed-at";
import {
  MAX_PACKAGE_APP_IDS,
  exceedsPackageLimit,
  packageRequestAppIds,
  pageSelectionState,
  setAppIds,
  toggleAppId
} from "./_lib/wishlist-package";
import { SYNC_STORES, syncStamp } from "./_lib/wishlist-sync";
import type {
  WishlistAcquireResult,
  WishlistItem,
  WishlistPackagePreview,
  WishlistResponse,
  WishlistState,
  WishlistSyncResponse
} from "./_lib/wishlist-contract";
import { AcquireDialog } from "./_components/acquire-dialog";
import { DEFAULT_FILTERS, filtersFromUrl, hasDefaultFilters, queryFilters, WISHLIST_SOURCES, type TriState, type WishlistFilters, type WishlistSource } from "./_lib/wishlist-filters";

const SOURCE_LABELS: Readonly<Record<WishlistSource, string>> = { keyshop: "Keyshop", official: "Tienda oficial", steam: "Steam" };

const dateFormatter = new Intl.DateTimeFormat("es-MX", { dateStyle: "medium" });
const shortDateFormatter = new Intl.DateTimeFormat("es-MX", { day: "2-digit", month: "short" });
// El tooltip del distintivo de antigüedad necesita la hora, no solo el día.
const fullDateTimeFormatter = new Intl.DateTimeFormat("es-MX", { dateStyle: "medium", timeStyle: "short" });

// Los mínimos llegan en MXN; la procedencia indica si el ganador es una estimación FX.
const MXN = "MXN";

// Preferencias puramente visuales: viven en localStorage. El umbral de descuento no está aquí porque
// ese es del backend (se guarda con `updateWishlistPreferences`).
const WISHLIST_PAGE_SIZES = [10, 25, 50, 100];
const PAGE_SIZE_STORAGE_KEY = "wishlist.pageSize.v1";
const WISHLIST_SORTS = ["priority", "name", "bestPrice", "bestDiscount", "officialDiscount", "keyshopDiscount", "officialPrice", "keyshopPrice"] as const;
type WishlistSort = (typeof WISHLIST_SORTS)[number];



// El normalizador ya descarta fechas inválidas; el guard evita que Intl.format lance si algo se cuela.
function formatDateTime(value: string | null) {
  if (!value) return null;
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? null : dateFormatter.format(date);
}

function formatFullDateTime(value: string | null) {
  if (!value) return null;
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? null : fullDateTimeFormatter.format(date);
}

// El formateo de importes (`formatMinor`, `PriceValue`, `PriceFact`) vive en
// `components/ui/price-value.tsx` y lo comparten esta página y la biblioteca.

// La prioridad de Steam no se usa para ordenar por defecto, así que en la tarjeta vive como dato
// discreto junto al AppID, no como columna destacada.
const RATE_LIMIT_HINT =
  "Los refrescos por juego están limitados a 6 por minuto por IP: si se alcanzó el límite, espera un minuto y vuelve a intentar.";

function rowRefreshError(cause: unknown): string {
  if (cause && typeof cause === "object" && "code" in cause && cause.code === "RATE_LIMITED") {
    return RATE_LIMIT_HINT;
  }

  const message = cause instanceof Error ? cause.message.trim() : "";
  return message || "No se pudieron actualizar los precios.";
}

function withoutRowError(current: Readonly<Record<number, string>>, appId: number) {
  if (!(appId in current)) return current;
  const next = { ...current };
  delete next[appId];
  return next;
}

// Portada apaisada decorativa: el encabezado contiguo identifica el juego.
function WishlistThumb({ src, className }: { readonly src: string | null; readonly className?: string }) {
  const [failed, setFailed] = useState(false);
  const image = src && !failed ? src : null;

  return (
    <span
      className={cn(
        "mx-auto flex aspect-video w-9/10 items-center justify-center overflow-hidden rounded-[var(--radius-sm)] border border-default bg-[var(--color-surface-2)]",
        className
      )}
    >
      {image ? (
        <img
          src={image}
          alt=""
          width={120}
          height={45}
          loading="lazy"
          decoding="async"
          onError={() => setFailed(true)}
          className="h-full w-full object-cover"
        />
      ) : (
        <Gamepad2 className="h-4 w-4 text-muted sm:h-5 sm:w-5" aria-hidden="true" />
      )}
    </span>
  );
}

// La fila dice qué proveedor está sincronizado y cuándo, uno por uno: un proveedor caído conserva su
// fecha vieja mientras los demás avanzan, y eso es justo lo que hay que poder ver. El ITAD sustituye al
// badge «Identificado en ITAD»: la identidad del juego es una de las cosas que esta columna informa.
// El mapeo proveedor → campo vive en `_lib/wishlist-sync.ts`, con test propio.

// Short date keeps the five-provider matrix readable without widening the table.
function formatShortDate(value: string | null) {
  if (!value) return null;
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? null : shortDateFormatter.format(date);
}

const SYNC_SHORT_LABELS = {
  steam: "St",
  itad: "IT",
  ggdeals: "GG",
  epic: "Ep",
  microsoft: "MS"
} as const;

function SyncBadges({ item }: { readonly item: WishlistItem }) {
  return (
    <div className="w-fit min-w-[13rem]" aria-label="Fechas de sincronización por proveedor">
      <div className="grid grid-cols-5 gap-x-1 text-center text-[0.625rem] font-semibold leading-4 text-muted" aria-hidden="true">
        {SYNC_STORES.map((store) => (
          <span key={store.key}>{SYNC_SHORT_LABELS[store.key]}</span>
        ))}
      </div>
      <div className="grid grid-cols-5 gap-x-1 text-center text-[0.625rem] tabular-nums leading-4">
        {SYNC_STORES.map((store) => {
          const stamp = formatShortDate(syncStamp(item, store));
          return (
            <span
              key={store.key}
              className={cn("rounded-sm px-0.5", stamp ? "text-secondary" : "text-muted")}
              title={stamp ? `${store.label}: última sincronización ${stamp}` : `${store.label}: sin sincronizar`}
            >
              {stamp ?? "—"}
              <span className="sr-only">{`${store.label}: ${stamp ? `última sincronización ${stamp}` : "sin sincronización"}`}</span>
            </span>
          );
        })}
      </div>
    </div>
  );
}

// Misma forma que `PriceFact` para los valores que no son importes (porcentajes y scores).
function MetricFact({ label, children }: { readonly label: string; readonly children: ReactNode }) {
  return (
    <div className="min-w-0">
      <p className="text-xs text-muted">{label}</p>
      {children}
    </div>
  );
}

// El descuento se calcula contra el precio base de Steam: positivo cuando el mejor precio es más bajo
// (se pinta "-42.5%") y negativo cuando es más caro (se pinta "+3.0%"). Es un porcentaje, no un importe.
function formatDiscountPercent(value: number | null) {
  if (value === null) return "—";
  const sign = value > 0 ? "-" : value < 0 ? "+" : "";
  return `${sign}${Math.abs(value).toFixed(1)}%`;
}

function DiscountValue({ value }: { readonly value: number | null }) {
  return value === null ? (
    <span className="text-muted">—</span>
  ) : (
    <span className={value > 0 ? "text-success" : "text-primary"}>{formatDiscountPercent(value)}</span>
  );
}

// Banda discreta del score: solo cambia el tono del badge, el número siempre está escrito.
function scoreBadgeTone(score: number) {
  if (score >= 7) return "tabler-badge-success";
  if (score >= 4) return "tabler-badge-info";
  return "tabler-badge-muted";
}

function ScoreValue({ score }: { readonly score: number | null }) {
  return score === null ? (
    <span className="text-muted">—</span>
  ) : (
    <span className={cn("tabler-badge", scoreBadgeTone(score))}>{score.toFixed(1)}</span>
  );
}

// Un score por banda: el descuento se mide contra el precio base de Steam y el bonus por cercanía al
// mínimo histórico entra aunque el descuento no llegue al umbral.
function itemScore(item: WishlistItem, bestMinor: number | null, minViableDiscountPercent: number): number | null {
  return dealScore({
    basePriceMinor: item.basePriceMinor,
    baseCurrency: item.baseCurrency,
    bestMinor,
    historyLowMinor: item.historyLowMinor,
    historyLowCurrency: item.historyLowCurrency,
    minViableDiscountPercent
  });
}

// Reloj de la página. Arranca en `null` —el HTML del servidor y la primera hidratación dicen «todavía sin
// reloj», así que coinciden en vez de calcular dos «ahora» distintos— y toma la primera muestra en un efecto,
// ya en el cliente. Se vuelve a muestrear cada minuto para que una fecha futura pueda volverse pasada y para
// que el borde de las 24 h se cruce con el reloj y no con una recarga.
//
// Es uno solo por lista: se crea aquí y baja como prop a cada tarjeta, así que no hay un temporizador por fila.
// Un «ahora» calculado al cargar el módulo no serviría: el proceso del servidor vive entre peticiones y el
// cliente carga en otro instante, de modo que congelarlo no da paridad de hidratación, da un reloj parado.
function useWishlistClock(): number | null {
  const [nowMs, setNowMs] = useState<number | null>(null);

  useEffect(() => {
    // La muestra va dentro del efecto, nunca en el cuerpo del render.
    const sample = () => setNowMs((current) => advanceObservedAtClock(current, Date.now()));
    sample();
    const timer = setInterval(sample, OBSERVED_AT_CLOCK_TICK_MS);
    return () => clearInterval(timer);
  }, []);

  return nowMs;
}

// Precio de banda (oficial / keyshop) con el distintivo de cuándo se observó ESE precio, en la misma línea
// del importe. Repite la forma de `PriceFact` —etiqueta arriba, importe abajo— que ya usa la tabla compacta,
// y añade el distintivo al lado sin mover el importe de sitio.
function BandPriceFact({ label, amountMinor, currency, observedAt, nowMs }: {
  readonly label: string;
  readonly amountMinor: number | null;
  readonly currency: string | null;
  // Opcional en el contrato: un payload anterior no lo manda, y el distintivo lo trata como desconocido.
  readonly observedAt: string | null | undefined;
  // Reloj de la página; null hasta que monta (ver `useWishlistClock`).
  readonly nowMs: number | null;
}) {
  return (
    <div className="min-w-0">
      <p className="text-xs text-muted">{label}</p>
      <span className="flex min-w-0 flex-wrap items-baseline gap-x-1.5 gap-y-1">
        <PriceValue amountMinor={amountMinor} currency={currency} />
        <ObservedAtBadge amountMinor={amountMinor} observedAt={observedAt} nowMs={nowMs} />
      </span>
    </div>
  );
}

// Antigüedad del precio de la banda que acompaña. Sin precio no hay nada que fechar, así que el distintivo
// desaparece en vez de decir «Fecha desconocida» al lado de un «—». Con precio y sin fecha legible sí se
// dice desconocida: es un hecho sobre el dato, no una invención, y nunca se rellena con el sello del
// proveedor ni con la fecha de refresco de la fila (dirían cuándo corrió el proveedor, no cuándo se leyó
// este importe). El texto corto viene del helper puro; aquí solo se elige el tono y la fecha completa.
function ObservedAtBadge({ amountMinor, observedAt, nowMs }: { readonly amountMinor: number | null; readonly observedAt: string | null | undefined; readonly nowMs: number | null }) {
  if (amountMinor === null) return null;

  const badge = observedAtBadge(observedAt, nowMs);
  // Sin reloj todavía no hay distintivo: la primera pintura (servidor e hidratación) no adivina el «ahora».
  if (badge === null) return null;

  const full = formatFullDateTime(badge.observedAt);
  const tone = badge.status === "recent" ? "tabler-badge-success"
    : badge.status === "stale" ? "tabler-badge-warning" : "tabler-badge-muted";

  return (
    <span
      className={cn("tabler-badge", tone)}
      title={full === null ? "Precio observado en fecha desconocida" : `Precio observado el ${full}`}
    >
      {badge.label}
      <span className="sr-only">{full === null ? " (precio observado en fecha desconocida)" : ` (precio observado el ${full})`}</span>
    </span>
  );
}

// Los cuatro valores que no son importes directos (descuentos y scores): viven en la zona de
// «Más detalle» de la tarjeta compacta.
function MobileMetrics({ item, minViableDiscountPercent }: { readonly item: WishlistItem; readonly minViableDiscountPercent: number }) {
  return (
    <>
      <MetricFact label="% dto. oficial">
        <DiscountValue value={discountPercent(item.basePriceMinor, item.baseCurrency, item.bestOfficialMinor)} />
      </MetricFact>
      <MetricFact label="% dto. keys">
        <DiscountValue value={discountPercent(item.basePriceMinor, item.baseCurrency, item.bestKeyshopMinor)} />
      </MetricFact>
      <MetricFact label="Deal oficial">
        <ScoreValue score={itemScore(item, item.bestOfficialMinor, minViableDiscountPercent)} />
      </MetricFact>
      <MetricFact label="Deal keys">
        <ScoreValue score={itemScore(item, item.bestKeyshopMinor, minViableDiscountPercent)} />
      </MetricFact>
    </>
  );
}

interface ThresholdControlProps {
  readonly value: number;
  readonly onCommit: (next: number) => Promise<void>;
}

// El umbral vive en el backend: se edita aquí y se confirma al salir del campo o con Enter. Si el PUT
// falla, el campo vuelve al valor vigente y el error queda en línea, sin tocar el resto de la página.
function ThresholdControl({ value, onCommit }: ThresholdControlProps) {
  const inputId = useId();
  const [draft, setDraft] = useState(String(value));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setDraft(String(value));
  }, [value]);

  async function commit() {
    const parsed = Number(draft);
    if (!Number.isSafeInteger(parsed) || parsed < 0 || parsed > 95) {
      setError("Escribe un número entero entre 0 y 95.");
      return;
    }
    if (parsed === value) {
      setError(null);
      setDraft(String(value));
      return;
    }

    setSaving(true);
    setError(null);
    try {
      await onCommit(parsed);
    } catch (cause) {
      setDraft(String(value));
      setError(cause instanceof Error && cause.message ? cause.message : "No se pudo guardar el descuento mínimo viable.");
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="flex flex-wrap items-center gap-2">
      <label htmlFor={inputId} className="text-xs font-medium text-secondary">
        Descuento mínimo viable %
      </label>
      <input
        id={inputId}
        type="number"
        inputMode="numeric"
        min={0}
        max={95}
        step={1}
        value={draft}
        disabled={saving}
        onChange={(event) => setDraft(event.target.value)}
        onBlur={() => void commit()}
        onKeyDown={(event) => {
          if (event.key === "Enter") {
            event.preventDefault();
            void commit();
          }
        }}
        className="input-semantic h-8 w-20 text-xs"
      />
      <span className="text-xs text-muted">Ajusta los dos scores de deal. Se guarda con Enter o al salir del campo.</span>
      <span className="sr-only" aria-live="polite">
        {saving ? "Guardando el descuento mínimo viable..." : ""}
      </span>
      {error ? (
        <p role="alert" className="text-xs text-danger">
          {error}
        </p>
      ) : null}
    </div>
  );
}

// Cada estado explica qué pasa y qué hacer. La wishlist privada es la trampa real de la API de Steam:
// devuelve lo mismo que una wishlist sin juegos, así que nunca se muestra como "0 juegos".
function StateNotice({ state }: { readonly state: WishlistState }) {
  if (state === "no_steam_id") {
    return (
      <Alert variant="info">
        <p className="text-sm font-semibold text-primary">Falta configurar tu SteamID64.</p>
        <p className="mt-1 text-sm text-secondary">
          La wishlist se importa desde Steam y la cuenta todavía no tiene su SteamID64 (17 dígitos). Se
          configura en el perfil del usuario.
        </p>
        <Link
          href="/users"
          className="btn-secondary-semantic mt-3 inline-flex h-10 items-center px-4 text-sm font-semibold focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[color:var(--color-border-focus)]"
        >
          Configurar en Usuarios
        </Link>
      </Alert>
    );
  }

  if (state === "inaccessible") {
    return (
      <Alert variant="info">
        <p className="text-sm font-semibold text-primary">
          La wishlist es privada o el perfil no es accesible.
        </p>
        <p className="mt-1 text-sm text-secondary">
          Steam no devuelve ningún juego cuando el perfil o la wishlist no son públicos. Para poder
          importarla, tu perfil y tu wishlist de Steam deben ser públicas.
        </p>
      </Alert>
    );
  }

  if (state === "never_synced") {
    return (
      <Alert variant="info">
        <p className="text-sm font-semibold text-primary">Aún no hay ninguna sincronización.</p>
        <p className="mt-1 text-sm text-secondary">
          Esta cuenta todavía no ha importado su wishlist de Steam. Usa «Sincronizar ahora» para traerla.
        </p>
      </Alert>
    );
  }

  return null;
}

function WishlistRowMeta({ item }: { readonly item: WishlistItem }) {
  const added = formatDateTime(item.addedAt);
  const refreshed = formatDateTime(item.refreshedAt);

  return (
    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted">
      <span>Alta {added ?? "—"}</span>
      <span>Actualizado {refreshed ?? "—"}</span>
      <SyncBadges item={item} />
    </div>
  );
}

function SyncReport({ report }: { readonly report: WishlistSyncResponse }) {
  const syncedDisplay = formatDateTime(report.syncedAt);

  return (
    <section className="app-card space-y-3 p-4" aria-labelledby="wishlist-report-heading" aria-live="polite">
      <h3 id="wishlist-report-heading" className="text-sm font-semibold tracking-tight text-primary">
        Resultado de la sincronización
      </h3>
      <ul className="flex flex-wrap items-center gap-2">
        <li><span className="tabler-badge tabler-badge-success">Importados {report.added}</span></li>
        <li><span className="tabler-badge tabler-badge-info">Traídos de Steam {report.fetchedFromSteam}</span></li>
        <li>
          <span className={cn("tabler-badge", report.fetchFailed > 0 ? "tabler-badge-danger" : "tabler-badge-muted")}>
            Fallidos de Steam {report.fetchFailed}
          </span>
        </li>
        <li><span className="tabler-badge tabler-badge-info">Actualizados {report.updated}</span></li>
        <li><span className="tabler-badge tabler-badge-muted">Eliminados {report.removed}</span></li>
        <li><span className="tabler-badge tabler-badge-info">Refrescados {report.refreshed}</span></li>
        <li>
          <span className={cn("tabler-badge", report.failed > 0 ? "tabler-badge-danger" : "tabler-badge-muted")}>
            Fallidos {report.failed}
          </span>
        </li>
        <li><span className="tabler-badge tabler-badge-muted">{report.itemCount} en la wishlist</span></li>
      </ul>
      {/* «Refrescados» y «Fallidos» son de precios: el sync no los toca, por eso van en 0. */}
      <p className="text-xs text-muted">
        Esta sincronización solo importa la lista y trae de Steam los juegos que faltaban. No refresca
        precios de ofertas: eso es el botón «Sincronizar» de cada juego y la actualización diaria, así que
        «Refrescados» y «Fallidos» van en 0.
      </p>
      <p className="text-xs text-muted">
        {syncedDisplay ? `Última sincronización ${syncedDisplay}` : "El servidor no informó la fecha de sincronización"}
      </p>
    </section>
  );
}

interface RowRefreshButtonProps {
  readonly item: WishlistItem;
  readonly refreshing: boolean;
  readonly blocked: boolean;
  readonly onRefresh: (item: WishlistItem) => void;
}

function RowRefreshButton({ item, refreshing, blocked, onRefresh }: RowRefreshButtonProps) {
  return (
    <Button
      type="button"
      variant="secondary"
      className="h-7 w-full min-w-0 whitespace-nowrap px-1 text-[10px]"
      loading={refreshing}
      loadingText="..."
      disabled={blocked}
      aria-label={`Sincronizar los precios de ${item.name} (AppID ${item.appId})`}
      onClick={() => onRefresh(item)}
    >
      <RefreshCw className="h-3 w-3 shrink-0" aria-hidden="true" />
      Sync
    </Button>
  );
}

// El cálculo del paquete lo hace el servidor, con debounce: marcar varios juegos seguidos no debe
// convertirse en una petición por clic. Mientras llega, la barra no muestra el importe anterior como si
// fuera el nuevo.
const PACKAGE_DEBOUNCE_MS = 350;

interface PackageScenario {
  readonly subtotalMinor: number | null;
  readonly quoted: number;
  readonly missing: number;
}

// Un escenario del paquete. `scenario === null` es "todavía no se sabe" (cálculo en vuelo): no se pinta el
// número viejo ni un 0. Un subtotal `null` con escenario resuelto es "ningún juego cotizado", que se lee
// literal, nunca como un importe.
function PackageScenarioValue({
  label,
  scenario,
  currency
}: {
  readonly label: string;
  readonly scenario: PackageScenario | null;
  readonly currency: string;
}) {
  const display = scenario === null ? null : formatMinor(scenario.subtotalMinor, currency);
  const total = scenario === null ? null : scenario.quoted + scenario.missing;

  return (
    <div className="min-w-0 rounded-[var(--radius-md)] border border-default bg-[var(--color-surface-2)] p-3">
      <p className="text-xs font-semibold uppercase tracking-widest text-muted">{label}</p>
      {scenario === null ? (
        <p className="text-lg font-semibold text-muted">Calculando...</p>
      ) : display === null ? (
        <p className="text-lg font-semibold text-muted">Sin cotizar</p>
      ) : (
        <p className="deal-price text-lg font-semibold text-primary">{display}</p>
      )}
      <p className="text-xs text-muted">
        {scenario === null
          ? "Contando juegos..."
          : `${scenario.quoted} de ${total} cotizados${scenario.missing > 0 ? ` · ${scenario.missing} sin cotizar` : ""}`}
      </p>
    </div>
  );
}

interface PackageSummaryBarProps {
  readonly selectedCount: number;
  readonly preview: WishlistPackagePreview | null;
  readonly loading: boolean;
  readonly error: string | null;
  readonly reconciledAppIds: readonly number[];
  readonly onClear: () => void;
}

// Los dos subtotales son escenarios ALTERNATIVOS, no parciales de un total: nunca se suman entre sí. Por eso
// no hay campo combinado, cada uno vive en su tarjeta y la nota lo dice con palabras.
function PackageSummaryBar({
  selectedCount,
  preview,
  loading,
  error,
  reconciledAppIds,
  onClear
}: PackageSummaryBarProps) {
  const currency = preview?.currency ?? MXN;
  const pricedAt = preview ? formatDateTime(preview.pricedAt) : null;
  const scenariosReady = preview !== null && !loading;

  return (
    <section
      className="app-card-accent space-y-3 p-4"
      aria-labelledby="wishlist-package-heading"
      aria-live="polite"
      aria-busy={loading}
    >
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="space-y-0.5">
          <p className="text-xs font-semibold uppercase tracking-widest text-muted">Paquete seleccionado</p>
          <h3 id="wishlist-package-heading" className="text-base font-semibold tracking-tight text-primary">
            {selectedCount === 1 ? "1 juego seleccionado" : `${selectedCount} juegos seleccionados`}
          </h3>
        </div>
        <Button type="button" variant="secondary" className="h-8 px-3 text-xs" onClick={onClear}>
          <X className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          Limpiar selección
        </Button>
      </div>

      {error ? <Alert variant="danger">{error}</Alert> : null}

      <div className="grid gap-3 sm:grid-cols-2">
        <PackageScenarioValue
          label="Todo en oficial"
          currency={currency}
          scenario={
            scenariosReady
              ? {
                  subtotalMinor: preview.officialSubtotalMinor,
                  quoted: preview.officialQuoted,
                  missing: preview.officialMissing
                }
              : null
          }
        />
        <PackageScenarioValue
          label="Todo en keys"
          currency={currency}
          scenario={
            scenariosReady
              ? {
                  subtotalMinor: preview.keyshopSubtotalMinor,
                  quoted: preview.keyshopQuoted,
                  missing: preview.keyshopMissing
                }
              : null
          }
        />
      </div>

      {reconciledAppIds.length > 0 ? (
        <p className="text-xs text-muted">
          {reconciledAppIds.length === 1
            ? "1 juego de la selección ya no está en tu wishlist y salió del cálculo."
            : `${reconciledAppIds.length} juegos de la selección ya no están en tu wishlist y salieron del cálculo.`}
        </p>
      ) : null}

      <p className="text-xs text-muted">
        Son dos escenarios alternativos, no dos parciales de un total: el paquete cuesta una cifra si se
        compra todo en tiendas oficiales, u otra si se compra todo en keys. Nunca la suma de las dos.
      </p>
      <p className="text-xs text-muted">
        {pricedAt
          ? `Precios leídos el ${pricedAt}.`
          : "Todavía no se informó cuándo se leyeron los precios."}
        {" "}Ambos mínimos ya están convertidos a MXN.
      </p>
    </section>
  );
}

function CategoryBadges({ categories }: { readonly categories: readonly import("./_lib/wishlist-contract").WishlistCategory[] }) {
  if (categories.length === 0) return <span className="text-xs text-muted">Sin categoría</span>;
  return <span className="flex flex-wrap gap-1" aria-label="Categorías">{categories.map((category) => <span key={category.id} className="tabler-badge tabler-badge-info">{category.name}</span>)}</span>;
}

const NewCategoryForm = memo(function NewCategoryForm({
  busy,
  onCreate,
  onCancel
}: {
  readonly busy: boolean;
  readonly onCreate: (name: string) => Promise<void>;
  readonly onCancel: () => void;
}) {
  const [draft, setDraft] = useState("");

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const name = draft.trim();
    if (!name || busy) return;
    await onCreate(name);
    setDraft("");
  }

  return (
    <form className="flex flex-wrap items-center gap-2" onSubmit={(event) => { void submit(event); }}>
      <label htmlFor="wishlist-new-category" className="sr-only">Nombre de categoría</label>
      <input id="wishlist-new-category" autoFocus value={draft} onChange={(event) => setDraft(event.target.value)} maxLength={80} required placeholder="Nombre de categoría" className="input-semantic h-8 text-xs" />
      <Button type="submit" className="h-8 px-3 text-xs" loading={busy} loadingText="Creando">Crear</Button>
      <Button type="button" variant="ghost" className="h-8 px-3 text-xs" onClick={onCancel}>Cancelar</Button>
    </form>
  );
});

function CategoryModal({
  item,
  categories,
  disabled,
  onClose,
  onSaved,
  onItemCategoriesChanged,
  onError
}: {
  readonly item: WishlistItem | null;
  readonly categories: readonly import("./_lib/wishlist-contract").WishlistCategory[];
  readonly disabled: boolean;
  readonly onClose: () => void;
  readonly onSaved: () => void | Promise<void>;
  readonly onItemCategoriesChanged: (appId: number, categoryIds: readonly number[]) => void;
  readonly onError: (message: string) => void;
}) {
  const [value, setValue] = useState<number[]>([]);
  const [saving, setSaving] = useState(false);
  const closeButtonRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (!item) return;
    setValue(item.categories.map((category) => category.id));
    closeButtonRef.current?.focus();
    function onKeyDown(event: KeyboardEvent) {
      if (event.key === "Escape") onClose();
    }
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [item, onClose]);

  if (!item) return null;
  const currentItem = item;

  async function save() {
    const appId = currentItem.appId;
    setSaving(true);
    try {
      await replaceWishlistItemCategories(appId, value);
      onItemCategoriesChanged(appId, value);
      await onSaved();
      onClose();
    } catch (cause) {
      onError(cause instanceof Error ? cause.message : "No se pudieron guardar las categorías.");
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4" role="presentation" onMouseDown={(event) => { if (event.target === event.currentTarget) onClose(); }}>
      <div className="app-card w-full max-w-md space-y-4 p-5 shadow-xl" role="dialog" aria-modal="true" aria-labelledby="wishlist-category-dialog-title" aria-describedby="wishlist-category-dialog-help">
        <div>
          <h2 id="wishlist-category-dialog-title" className="text-lg font-semibold text-primary">Editar categorías</h2>
          <p className="mt-1 text-sm text-secondary">{currentItem.name}</p>
        </div>
        <label htmlFor="wishlist-category-dialog-select" className="text-sm font-medium text-primary">Categorías</label>
        <select id="wishlist-category-dialog-select" multiple value={value.map(String)} disabled={disabled || saving} onChange={(event) => setValue([...event.target.selectedOptions].map((option) => Number(option.value)))} className="input-semantic min-h-32 w-full" aria-describedby="wishlist-category-dialog-help">
          {categories.map((category) => <option key={category.id} value={category.id}>{category.name}</option>)}
        </select>
        <p id="wishlist-category-dialog-help" className="text-xs text-muted">Ctrl/Cmd permite varias categorías. Deja todo sin seleccionar para quitar todas.</p>
        <div className="flex justify-end gap-2">
          <Button ref={closeButtonRef} type="button" variant="ghost" onClick={onClose} disabled={saving}>Cancelar</Button>
          <Button type="button" onClick={() => void save()} loading={saving} loadingText="Guardando">Guardar</Button>
        </div>
      </div>
    </div>
  );
}

// Etiquetas en español del selector de orden: las mismas claves ordenables que ofrecía la tabla
// (`WISHLIST_SORTS`, el orden lo resuelve el servidor igual que antes).
const WISHLIST_SORT_OPTIONS: readonly { readonly value: WishlistSort; readonly label: string }[] = [
  { value: "priority", label: "Prioridad" },
  { value: "name", label: "Juego" },
  { value: "bestPrice", label: "Mejor precio" },
  { value: "bestDiscount", label: "Mayor descuento" },
  { value: "officialDiscount", label: "% dto. oficial" },
  { value: "keyshopDiscount", label: "% dto. keys" },
  { value: "officialPrice", label: "Mín. oficial" },
  { value: "keyshopPrice", label: "Mín. keys" }
];

// El buscador de la toolbar aplica mientras se escribe (retardo breve en `_lib/wishlist-search.ts`):
// Enter y el botón de limpiar aplican de inmediato. El commit solo cambia `search`, así que las ediciones
// pendientes del panel siguen esperando a «Aplicar filtros», y el orden conserva su propio estado.
function WishlistSearchInput({
  value,
  onChange,
  onCommit,
  onClear
}: {
  readonly value: string;
  readonly onChange: (value: string) => void;
  readonly onCommit: (value: string) => void;
  readonly onClear: () => void;
}) {
  const inputId = useId();

  return (
    <div className="flex items-center">
      <label className="sr-only" htmlFor={inputId}>
        Buscar por nombre o AppID
      </label>
      <div className="relative w-full max-w-xs">
        <Search className="pointer-events-none absolute left-2 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted" aria-hidden="true" />
        <input
          id={inputId}
          type="search"
          value={value}
          onChange={(event) => onChange(event.target.value)}
          onKeyDown={(event) => {
            if (event.key === "Enter") {
              event.preventDefault();
              onCommit(value);
            }
          }}
          placeholder="Buscar por nombre o AppID"
          className="input-semantic h-8 w-full pl-7 pr-7 text-xs"
        />
        {value ? (
          <button
            type="button"
            aria-label="Limpiar búsqueda"
            onClick={onClear}
            className="absolute right-1 top-1/2 -translate-y-1/2 rounded-sm p-0.5 text-muted hover:text-primary focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[color:var(--color-border-focus)]"
          >
            <X className="h-3.5 w-3.5" aria-hidden="true" />
          </button>
        ) : null}
      </div>
    </div>
  );
}

function WishlistSortControl({
  sorting,
  onSortingChange
}: {
  readonly sorting: SortingState;
  readonly onSortingChange: (next: SortingState) => void;
}) {
  const sortId = useId();
  const current = sorting.length > 0 && (WISHLIST_SORTS as readonly string[]).includes(sorting[0]?.id ?? "") ? sorting[0] : undefined;

  return (
    <div className="flex flex-wrap items-center gap-2">
      <label htmlFor={sortId} className="text-xs font-medium text-secondary">
        Ordenar por
      </label>
      <select
        id={sortId}
        value={current?.id ?? ""}
        onChange={(event) => {
          const id = event.target.value;
          onSortingChange(id === "" ? [] : [{ id, desc: current?.id === id ? (current?.desc ?? false) : false }]);
        }}
        className="input-semantic h-8 text-xs"
      >
        <option value="">Sin orden</option>
        {WISHLIST_SORT_OPTIONS.map((option) => (
          <option key={option.value} value={option.value}>
            {option.label}
          </option>
        ))}
      </select>
      <Button
        type="button"
        variant="secondary"
        className="h-8 px-2 text-xs"
        disabled={!current}
        onClick={() => {
          if (current) onSortingChange([{ id: current.id, desc: !current.desc }]);
        }}
        aria-label={current?.desc ? "Orden descendente: cambiar a ascendente" : "Orden ascendente: cambiar a descendente"}
      >
        {current?.desc ? (
          <ArrowDown className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
        ) : (
          <ArrowUp className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
        )}
        {current?.desc ? "Desc" : "Asc"}
      </Button>
    </div>
  );
}

// Paginador del servidor con la misma forma del grid: selector de filas, anterior/siguiente y
// «Página X de Y». El tamaño persiste en la misma clave de localStorage que usaba la tabla.
function WishlistPager({
  pagination,
  pageCount,
  onPaginationChange
}: {
  readonly pagination: PaginationState;
  readonly pageCount: number;
  readonly onPaginationChange: (next: PaginationState) => void;
}) {
  const pagerButtonClass =
    "btn-secondary-semantic h-7 px-2 text-[11px] disabled:opacity-50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[color:var(--color-border-focus)]";
  const pageSizeId = useId();

  return (
    <div className="flex flex-wrap items-center justify-between gap-2 rounded-[var(--radius-md)] border border-default bg-[var(--color-surface-2)] px-2 py-1.5">
      <div className="flex items-center gap-2">
        <label htmlFor={pageSizeId} className="text-[11px] text-muted">
          Filas
        </label>
        <select
          id={pageSizeId}
          value={String(pagination.pageSize)}
          onChange={(event) => onPaginationChange({ pageIndex: 0, pageSize: Number(event.target.value) })}
          className="input-semantic h-7 px-2 text-[11px]"
        >
          {WISHLIST_PAGE_SIZES.map((size) => (
            <option key={size} value={String(size)}>
              {size}
            </option>
          ))}
        </select>
      </div>
      <div className="flex items-center gap-1.5">
        <button
          type="button"
          className={pagerButtonClass}
          onClick={() => onPaginationChange({ ...pagination, pageIndex: Math.max(0, pagination.pageIndex - 1) })}
          disabled={pagination.pageIndex === 0}
        >
          Anterior
        </button>
        <span className="text-[11px] text-muted">
          Página {pagination.pageIndex + 1} de {pageCount}
        </span>
        <button
          type="button"
          className={pagerButtonClass}
          onClick={() => onPaginationChange({ ...pagination, pageIndex: pagination.pageIndex + 1 })}
          disabled={pagination.pageIndex + 1 >= pageCount}
        >
          Siguiente
        </button>
      </div>
    </div>
  );
}

// «Mejor precio» y «Mayor descuento» replican los accessors de las columnas que la tabla mostraba en
// escritorio y las tiles no: el mínimo en MXN de los dos escenarios y el mayor descuento de ambos.
function bestPriceMinor(item: WishlistItem): number | null {
  return wishlistWinner(item)?.priceMinor ?? null;
}

function bestDiscountValue(item: WishlistItem): number | null {
  return discountPercent(item.basePriceMinor, item.baseCurrency, bestPriceMinor(item));
}

// Detalle en modal: saca del flujo de la tarjeta las métricas secundarias sin perderlas.
function DetailModal({ item, clockMs, minViableDiscountPercent, onClose }: {
  readonly item: WishlistItem;
  readonly clockMs: number | null;
  readonly minViableDiscountPercent: number;
  readonly onClose: () => void;
}) {
  const closeButtonRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    closeButtonRef.current?.focus();
    function onKeyDown(event: KeyboardEvent) {
      if (event.key === "Escape") onClose();
    }
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [onClose]);

  const refreshed = formatDateTime(item.refreshedAt);
  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4"
      role="presentation"
      onMouseDown={(event) => { if (event.target === event.currentTarget) onClose(); }}
    >
      <div className="app-card max-h-[90vh] w-full max-w-3xl space-y-4 overflow-y-auto p-6 shadow-xl" role="dialog" aria-modal="true" aria-labelledby="wishlist-detail-dialog-title">
        <div className="flex items-start justify-between gap-3">
          <h2 id="wishlist-detail-dialog-title" className="text-xl font-semibold text-primary">{item.name}</h2>
          <Button ref={closeButtonRef} type="button" variant="ghost" className="h-7 px-2 text-xs" onClick={onClose}>Cerrar</Button>
        </div>
        <p className="text-xs text-muted">AppID {item.appId}{item.priority !== null ? ` · Prioridad ${item.priority}` : ""} · Actualizado {refreshed ?? "—"}</p>
        <div className="grid grid-cols-2 gap-x-5 gap-y-4 text-sm">
          <PriceFact label="Precio base Steam" amountMinor={item.basePriceMinor} currency={item.baseCurrency} className="text-secondary" />
          <BandPriceFact label="Mín. oficial" amountMinor={item.bestOfficialMinor} currency={MXN} observedAt={item.bestOfficialObservedAt} nowMs={clockMs} />
          <BandPriceFact label="Mín. keys" amountMinor={item.bestKeyshopMinor} currency={MXN} observedAt={item.bestKeyshopObservedAt} nowMs={clockMs} />
          <MobileMetrics item={item} minViableDiscountPercent={minViableDiscountPercent} />
        </div>
        <div className="border-t border-default pt-2"><WishlistRowMeta item={item} /></div>
      </div>
    </div>
  );
}

interface WishlistCardProps {
  readonly item: WishlistItem;
  readonly selected: boolean;
  readonly onToggleSelect: (appId: number, checked: boolean) => void;
  readonly refreshingAppId: number | null;
  readonly rowErrors: Readonly<Record<number, string>>;
  readonly minViableDiscountPercent: number;
  // Reloj compartido de la lista: nulo hasta montar. Sin él, el distintivo no se pinta.
  readonly clockMs: number | null;
  readonly onRefresh: (item: WishlistItem) => void;
  readonly onEditCategories: (item: WishlistItem, trigger: HTMLButtonElement) => void;
  readonly onAcquire: (item: WishlistItem, trigger: HTMLButtonElement) => void;
  readonly onOpenDetail: (item: WishlistItem, trigger: HTMLButtonElement) => void;
}

// Resumen siempre visible: la portada arriba y, debajo, el precio a la izquierda con sus propiedades a la
// derecha cuando la tarjeta tiene ancho. Métricas por banda e identificación en expansión nativa.
function WishlistCard({
  item,
  selected,
  onToggleSelect,
  refreshingAppId,
  rowErrors,
  minViableDiscountPercent,
  clockMs,
  onRefresh,
  onEditCategories,
  onAcquire,
  onOpenDetail
}: WishlistCardProps) {
  const winner = wishlistWinner(item);
  const bestDiscount = bestDiscountValue(item);
  const score = itemScore(item, winner?.priceMinor ?? null, minViableDiscountPercent);
  const estimated = winner?.pricingType === "fx_estimate";
  const sourceBadgeClass = winner?.badge === "Steam" ? "tabler-badge-info"
    : winner?.badge === "Tienda oficial" || winner?.badge === "Tienda autorizada" ? "tabler-badge-success"
    : winner?.badge === "Keyshop" ? "tabler-badge-warning" : "tabler-badge-neutral";

  return (
    <li className={cn("app-card min-w-0 space-y-2 p-3", selected && "border-[color:var(--color-accent)]")}>
      <WishlistThumb src={item.imageUrl} />
      <div className="min-w-0 space-y-2">
        <div className="flex items-start gap-2">
          <input
            type="checkbox"
            aria-label={`Seleccionar ${item.name}`}
            checked={selected}
            onChange={(event) => onToggleSelect(item.appId, event.target.checked)}
            className="mt-1 h-4 w-4 shrink-0 accent-[var(--color-accent)]"
          />
          <div className="min-w-0 flex-1 space-y-1">
            <h2 className="text-sm font-semibold leading-tight">
              <Link href={`/games/${item.appId}`} className="block text-primary hover:text-accent hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[color:var(--color-border-focus)]">
                {item.name}
              </Link>
            </h2>
            <CategoryBadges categories={item.categories} />
            {item.ownedStores.length > 0 ? <p className="text-[11px] font-medium text-success">Ya adquirido en: {item.ownedStores.join(", ")}</p> : null}
          </div>
        </div>
        <div className="space-y-1">
          <p className="text-[11px] text-muted">Mejor precio</p>
          <p className={cn("deal-price text-lg font-bold leading-tight", bestDiscount !== null && bestDiscount > 0 ? "text-success" : "text-primary")}>
            {estimated && winner ? "≈ " : ""}{formatMinor(winner?.priceMinor ?? null, MXN) ?? "—"}
          </p>
          {winner && <div className="flex flex-wrap items-center gap-1.5">
            <span className={cn("tabler-badge", sourceBadgeClass)}>{winner.badge}</span>
            <ObservedAtBadge amountMinor={winner.priceMinor} observedAt={winner.observedAt} nowMs={clockMs} />
            {winner.label && <span className="truncate text-[11px] text-secondary">{winner.label}</span>}
            {estimated && <span className="text-[11px] text-muted">FX</span>}
          </div>}
          <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs">
            <span className="text-muted">% dto. <DiscountValue value={bestDiscount} /></span>
            <span className="text-muted">Deal <ScoreValue score={score} /></span>
            <Link
              href={`/games/${item.appId}`}
              className="font-semibold text-accent hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[color:var(--color-border-focus)]"
            >
              Ver precios
            </Link>
          </div>
        </div>
        <div className="grid w-full grid-cols-4 items-center gap-1 border-t border-default pt-1.5">
          <Button type="button" variant="secondary" className="h-7 w-full min-w-0 whitespace-nowrap px-1 text-[10px]" onClick={(event) => onEditCategories(item, event.currentTarget)}>
            Categorías
          </Button>
          <Button type="button" variant="primary" className="h-7 w-full min-w-0 whitespace-nowrap px-1 text-[10px]" onClick={(event) => onAcquire(item, event.currentTarget)}>
            Biblioteca
          </Button>
          <Button type="button" variant="ghost" className="h-7 w-full min-w-0 whitespace-nowrap px-1 text-[10px]" onClick={(event) => onOpenDetail(item, event.currentTarget)}>
            Detalle
          </Button>
          <RowRefreshButton item={item} refreshing={refreshingAppId === item.appId} blocked={refreshingAppId !== null && refreshingAppId !== item.appId} onRefresh={onRefresh} />
        </div>
        {rowErrors[item.appId] ? <p role="alert" className="text-xs text-danger">{rowErrors[item.appId]}</p> : null}
      </div>
    </li>
  );
}

interface WishlistItemsProps {
  readonly items: readonly WishlistItem[];
  readonly categories: readonly import("./_lib/wishlist-contract").WishlistCategory[];
  readonly onCategoriesChanged: (created?: import("./_lib/wishlist-contract").WishlistCategory) => void | Promise<void>;
  readonly onItemCategoriesChanged: (appId: number, categoryIds: readonly number[]) => void;
  readonly onAcquired: (item: WishlistItem, result: WishlistAcquireResult) => void;
  readonly onBatchCategoriesChanged: (categoryId: number, appIds: readonly number[], remove: boolean) => void;
  readonly onToast: (message: string, variant: "success" | "error") => void;
  readonly refreshingAppId: number | null;
  readonly rowErrors: Readonly<Record<number, string>>;
  readonly minViableDiscountPercent: number;
  readonly onThresholdCommit: (next: number) => Promise<void>;
  readonly onRefresh: (item: WishlistItem) => void;
  readonly search: string;
  readonly onSearchChange: (value: string) => void;
  readonly onSearchCommit: (value: string) => void;
  readonly onSearchClear: () => void;
  readonly pagination: PaginationState;
  readonly onPaginationChange: (next: PaginationState) => void;
  readonly sorting: SortingState;
  readonly onSortingChange: (next: SortingState) => void;
  readonly totalItems: number;
  readonly loading: boolean;
  readonly tableError: string | null;
  readonly draftFilters: WishlistFilters;
  readonly onDraftFiltersChange: (next: WishlistFilters) => void;
  readonly filtersOpen: boolean;
  readonly onFiltersOpenChange: (open: boolean) => void;
  readonly onApplyFilters: () => void;
  readonly onClearFilters: () => void;
}

function WishlistItems({
  items,
  categories,
  onCategoriesChanged,
  onItemCategoriesChanged,
  onAcquired,
  onBatchCategoriesChanged,
  onToast,
  refreshingAppId,
  rowErrors,
  minViableDiscountPercent,
  onThresholdCommit,
  onRefresh,
  search,
  onSearchChange,
  onSearchCommit,
  onSearchClear,
  pagination,
  onPaginationChange,
  sorting,
  onSortingChange,
  totalItems,
  loading,
  tableError,
  draftFilters,
  onDraftFiltersChange,
  filtersOpen,
  onFiltersOpenChange,
  onApplyFilters,
  onClearFilters
}: WishlistItemsProps) {

  // Un solo reloj para toda la lista: todas las tarjetas comparten la misma muestra y el mismo temporizador.
  const clockMs = useWishlistClock();
  const [selectedAppIds, setSelectedAppIds] = useState<ReadonlySet<number>>(() => new Set<number>());
  const [categoryFeedback, setCategoryFeedback] = useState("");
  const [categoryFormOpen, setCategoryFormOpen] = useState(false);
  const [batchCategoryId, setBatchCategoryId] = useState<number | "">("");
  const [categoryBusy, setCategoryBusy] = useState(false);
  const [categoryItem, setCategoryItem] = useState<WishlistItem | null>(null);
  const categoryButtonRef = useRef<HTMLButtonElement>(null);
  const categoryTriggerRef = useRef<HTMLButtonElement>(null);
  const closeCategoryModal = useCallback(() => {
    setCategoryItem(null);
    requestAnimationFrame(() => categoryTriggerRef.current?.focus());
  }, []);
  // Alta desde la wishlist: el mismo patrón de foco que el modal de categorías, con la tarjeta como
  // disparador. Si el alta quitó el juego de la wishlist, el disparador ya no está en el DOM, así que el
  // foco vuelve a la sección de juegos en vez de perderse en el <body>.
  const [acquireItem, setAcquireItem] = useState<WishlistItem | null>(null);
  const [detailItem, setDetailItem] = useState<WishlistItem | null>(null);
  const detailTriggerRef = useRef<HTMLButtonElement | null>(null);
  const acquireTriggerRef = useRef<HTMLButtonElement | null>(null);
  const itemsSectionRef = useRef<HTMLElement | null>(null);
  const closeAcquireDialog = useCallback(() => {
    setAcquireItem(null);
    requestAnimationFrame(() => {
      const trigger = acquireTriggerRef.current;
      if (trigger?.isConnected) trigger.focus();
      else itemsSectionRef.current?.focus();
    });
  }, []);
  const [preview, setPreview] = useState<WishlistPackagePreview | null>(null);
  const [previewLoading, setPreviewLoading] = useState(false);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [reconciledAppIds, setReconciledAppIds] = useState<readonly number[]>([]);
  // Los descartes de peticiones viejas no se pintan: la última selección es la que manda.
  const previewRequestRef = useRef(0);
  const previewAbortRef = useRef<AbortController | null>(null);
  // The API already applied search/category filters to the page; never filter the partial page again.
  const filteredItems = items;
  const rangeStart = totalItems === 0 ? 0 : pagination.pageIndex * pagination.pageSize + 1;
  const rangeEnd = Math.min((pagination.pageIndex + 1) * pagination.pageSize, totalItems);

  // Un juego puede salir de la wishlist entre la selección y el cálculo (el sync lo sacó). La selección se
  // poda contra lo que la lista tiene hoy para que el total no cuente una fila que ya no existe.
  // La selección persiste entre páginas. Solo el preview servidor confirma AppIDs eliminados.

  useEffect(() => {
    const appIds = packageRequestAppIds(selectedAppIds);
    const requestId = previewRequestRef.current + 1;
    previewRequestRef.current = requestId;

    if (appIds.length === 0) {
      previewAbortRef.current?.abort();
      setPreview(null);
      setPreviewError(null);
      setPreviewLoading(false);
      return;
    }

    if (exceedsPackageLimit(selectedAppIds)) {
      setPreview(null);
      setPreviewError(
        `Puedes calcular hasta ${MAX_PACKAGE_APP_IDS} juegos a la vez. Quita algunos de la selección para ver el total del paquete.`
      );
      setPreviewLoading(false);
      return;
    }

    setPreviewLoading(true);
    setPreviewError(null);
    previewAbortRef.current?.abort();
    const controller = new AbortController();
    previewAbortRef.current = controller;

    const timer = setTimeout(() => {
      void (async () => {
        try {
          const previewSignal = controller.signal;
          const result = await previewWishlistPackage(appIds, previewSignal);
          if (previewRequestRef.current !== requestId) return;
          setPreview(result);
          // El servidor dice qué AppIDs no son de tu wishlist: se quitan del set y se avisa, en vez de
          // dejar una selección que suma juegos que el cálculo ignoró.
          if (result.unmatchedAppIds.length > 0) {
            setReconciledAppIds(result.unmatchedAppIds);
            setSelectedAppIds((current) => setAppIds(current, result.unmatchedAppIds, false));
          }
        } catch (cause) {
          if (previewRequestRef.current !== requestId) return;
          setPreview(null);
          setPreviewError(
            cause instanceof Error && cause.message ? cause.message : "No se pudo calcular el paquete."
          );
        } finally {
          if (previewRequestRef.current === requestId) setPreviewLoading(false);
        }
      })();
    }, PACKAGE_DEBOUNCE_MS);

    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  }, [selectedAppIds]);

  function clearSelection() {
    // Sube el contador para invalidar cualquier respuesta en vuelo: sin esto, una petición ya enviada
    // podría repintar la barra después de limpiar la selección.
    previewRequestRef.current += 1;
    setSelectedAppIds(new Set<number>());
    setPreview(null);
    setPreviewError(null);
    setPreviewLoading(false);
    setReconciledAppIds([]);
  }

  const createCategory = useCallback(async (name: string) => {
    if (!name || categoryBusy) return;
    setCategoryBusy(true); setCategoryFeedback("");
    try {
      const category = await createWishlistCategory(name);
      setCategoryFormOpen(false);
      // La creación ya devuelve la categoría completa: actualizar el estado local evita repetir GET /api/wishlist,
      // que además vuelve a cargar precios, ownership y todas las asignaciones.
      onCategoriesChanged(category);
      setCategoryFeedback("Categoría creada.");
      onToast("Categoría creada.", "success");
      categoryButtonRef.current?.focus();
    } catch (cause) {
      const message = cause instanceof Error ? cause.message : "No se pudo crear la categoría.";
      setCategoryFeedback(message);
      onToast(message, "error");
    } finally {
      setCategoryBusy(false);
    }
  }, [categoryBusy, onCategoriesChanged, onToast]);

  async function applyBatchCategory(remove: boolean) {
    if (batchCategoryId === "" || selectedAppIds.size === 0 || categoryBusy) return;
    const appIds = [...new Set(selectedAppIds)].slice(0, 200);
    setCategoryBusy(true); setCategoryFeedback("");
    try {
      if (remove) await removeWishlistCategoryItems(batchCategoryId, appIds);
      else await assignWishlistCategory(batchCategoryId, appIds);
      onBatchCategoriesChanged(batchCategoryId, appIds, remove);
      await onCategoriesChanged();
      const message = remove ? "Categoría quitada de selección." : "Categoría asignada a selección.";
      setCategoryFeedback(message);
      onToast(message, "success");
    } catch (cause) {
      const message = cause instanceof Error ? cause.message : "No se pudo actualizar la categoría.";
      setCategoryFeedback(message);
      onToast(message, "error");
    }
    finally { setCategoryBusy(false); }
  }

  // La selección vive en el estado del componente: la identidad es el AppID, así que ordenar,
  // filtrar o paginar no mueve la marca.
  const pageCount = Math.max(1, Math.ceil(totalItems / pagination.pageSize));

  return (
    <section ref={itemsSectionRef} tabIndex={-1} className="app-card space-y-4 p-5 outline-none" aria-labelledby="wishlist-items-heading">
      <div className="space-y-1">
        <p className="text-xs font-semibold uppercase tracking-widest text-muted">Juegos seguidos</p>
        <h2 id="wishlist-items-heading" className="text-xl font-semibold tracking-tight text-primary">En tu wishlist</h2>
        <p className="tabler-badge tabler-badge-muted">{items.length === 0 ? "0 juegos" : `${pagination.pageIndex * pagination.pageSize + 1}-${Math.min((pagination.pageIndex + 1) * pagination.pageSize, totalItems)} de ${totalItems} juegos`}</p>
        {selectedAppIds.size > 0 ? (
          <p className="tabler-badge tabler-badge-info">
            {selectedAppIds.size === 1 ? "1 seleccionado" : `${selectedAppIds.size} seleccionados`}
          </p>
        ) : null}
        <p className="text-xs text-muted">«Mín. oficial» y «Mín. keys» ya están en MXN. El precio base y el mínimo histórico se muestran en la moneda del proveedor, sin convertir.</p>
        <p className="text-xs text-muted">Junto a esos dos precios, {observedAtLabel("recent", OBSERVED_AT_FRESH_HOURS)} significa que el importe se leyó dentro de esa ventana y {observedAtLabel("stale", OBSERVED_AT_FRESH_HOURS)} que es más antiguo. {observedAtLabel("unknown", OBSERVED_AT_FRESH_HOURS)} avisa de que el importe existe pero no su fecha: nunca se rellena con la última sincronización del proveedor.</p>
        <p className="text-xs text-muted">«% dto.» se calcula contra el precio de lista de Steam (precio base) y «Deal» es un score híbrido de 0 a 10: 7 puntos por la escala del descuento frente al mínimo viable y 3 por la cercanía al mínimo histórico.</p>
      </div>
      <div className="overflow-hidden rounded-[var(--radius-md)] border border-default bg-[var(--color-surface-2)]">
        <button
          type="button"
          className="flex w-full items-center justify-between gap-3 px-3 py-3 text-left transition-colors hover:bg-[var(--color-surface-3)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-[color:var(--color-border-focus)] sm:px-4"
          aria-expanded={filtersOpen}
          aria-controls="wishlist-filters"
          onClick={() => onFiltersOpenChange(!filtersOpen)}
        >
          <span className="flex items-center gap-2">
            <SlidersHorizontal className="h-4 w-4 text-accent" aria-hidden="true" />
            <span className="text-sm font-semibold text-primary">Filtros</span>
          </span>
          <span className="text-xs text-muted">{filtersOpen ? "Ocultar" : "Mostrar"}</span>
        </button>
        {filtersOpen ? (
          <form id="wishlist-filters" className="grid gap-3 border-t border-default p-3 sm:p-4 md:grid-cols-4" onSubmit={(event) => { event.preventDefault(); onApplyFilters(); }} aria-label="Filtros de wishlist">
            <label className="flex flex-col gap-1 text-xs font-medium text-secondary md:col-span-2">
              <span>Buscar por nombre o AppID</span>
              <input type="search" value={draftFilters.search} onChange={(event) => onSearchChange(event.target.value)} placeholder="Ej. Hades o 1145360" className="input-semantic h-9 w-full pl-3 pr-2 text-xs" />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium text-secondary">
              <span>Compra</span>
              <select value={draftFilters.owned} onChange={(event) => onDraftFiltersChange({ ...draftFilters, owned: event.target.value as TriState })} className="input-semantic h-9 w-full pl-3 pr-2 text-xs">
                <option value="all">Todas</option><option value="yes">Sí</option><option value="no">No</option>
              </select>
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium text-secondary">
              <span>Suscripción</span>
              <select value={draftFilters.subscription} onChange={(event) => onDraftFiltersChange({ ...draftFilters, subscription: event.target.value as TriState })} className="input-semantic h-9 w-full pl-3 pr-2 text-xs">
                <option value="all">Todas</option><option value="yes">Sí</option><option value="no">No</option>
              </select>
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium text-secondary">
              <span>Precio mínimo (MXN)</span>
              <input type="number" min="0" inputMode="numeric" value={draftFilters.minPrice} onChange={(event) => onDraftFiltersChange({ ...draftFilters, minPrice: event.target.value })} placeholder="0" className="input-semantic h-9 w-full pl-3 pr-2 text-xs" />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium text-secondary">
              <span>Precio máximo (MXN)</span>
              <input type="number" min="0" inputMode="numeric" value={draftFilters.maxPrice} onChange={(event) => onDraftFiltersChange({ ...draftFilters, maxPrice: event.target.value })} placeholder="Sin límite" className="input-semantic h-9 w-full pl-3 pr-2 text-xs" />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium text-secondary">
              <span>Deal Score mínimo (0-10)</span>
              <input type="number" min="0" max="10" step="0.1" inputMode="decimal" value={draftFilters.dealScoreMin} onChange={(event) => onDraftFiltersChange({ ...draftFilters, dealScoreMin: event.target.value })} placeholder="Ej. 6.5" className="input-semantic h-9 w-full pl-3 pr-2 text-xs" />
            </label>
            <label className="flex items-end gap-2 pb-2 text-xs font-medium text-secondary">
              <input type="checkbox" checked={draftFilters.uncategorized} onChange={(event) => onDraftFiltersChange({ ...draftFilters, uncategorized: event.target.checked })} />
              <span>Sin categoría</span>
            </label>
            <fieldset className="flex flex-col gap-1 md:col-span-2">
              <legend className="mb-1 text-xs font-medium text-secondary">Categorías (selección múltiple, OR)</legend>
              <select multiple value={draftFilters.categoryIds.map(String)} size={Math.min(5, Math.max(3, categories.length))} onChange={(event) => onDraftFiltersChange({ ...draftFilters, categoryIds: [...event.target.selectedOptions].map((option) => Number(option.value)) })} className="input-semantic min-h-28 w-full p-2 text-xs" aria-label="Categorías">
                {categories.map((category) => <option key={category.id} value={category.id}>{category.name} ({category.itemCount})</option>)}
              </select>
              <p className="text-[11px] text-muted">Ctrl/Cmd para elegir varias; sin selección se incluyen todas.</p>
            </fieldset>
            <fieldset className="flex flex-col gap-1 md:col-span-2">
              <legend className="mb-1 text-xs font-medium text-secondary">Fuente del mejor precio (multiselección)</legend>
              <div className="flex min-h-9 flex-wrap items-center gap-x-4 gap-y-2 rounded-[var(--radius-sm)] border border-default bg-[var(--color-surface-2)] px-3 py-2">
                {WISHLIST_SOURCES.map((source) => (
                  <label key={source} className="flex items-center gap-1.5 text-xs text-secondary">
                    <input
                      type="checkbox"
                      checked={draftFilters.sources.includes(source)}
                      onChange={(event) => onDraftFiltersChange({
                        ...draftFilters,
                        sources: event.target.checked
                          ? [...draftFilters.sources, source]
                          : draftFilters.sources.filter((current) => current !== source)
                      })}
                    />
                    {SOURCE_LABELS[source]}
                  </label>
                ))}
              </div>
              <p className="text-[11px] text-muted">Sin marcar: todas las fuentes. Con varias marcadas: cualquiera de ellas.</p>
            </fieldset>
            <div className="flex flex-wrap justify-end gap-2 md:col-span-full"><Button type="button" variant="secondary" onClick={onClearFilters}>Limpiar filtros</Button><Button type="submit">Aplicar filtros</Button></div>
          </form>
        ) : null}
      </div>
      <div className="flex flex-wrap items-center gap-2" aria-label="Categorías">
        <Button ref={categoryButtonRef} type="button" variant="secondary" className="h-8 px-3 text-xs" onClick={() => setCategoryFormOpen((open) => !open)}>Nueva categoría</Button>
        {categoryFormOpen ? <NewCategoryForm busy={categoryBusy} onCreate={createCategory} onCancel={() => { setCategoryFormOpen(false); categoryButtonRef.current?.focus(); }} /> : null}
        <span className="sr-only" aria-live="polite">{categoryFeedback}</span>
        {selectedAppIds.size > 0 ? <div className="flex flex-wrap items-center gap-2" aria-label="Acciones de categorías para selección">
          <label htmlFor="wishlist-batch-category" className="sr-only">Categoría seleccionada</label>
          <select id="wishlist-batch-category" value={batchCategoryId} onChange={(event) => setBatchCategoryId(event.target.value ? Number(event.target.value) : "")} className="input-semantic h-8 text-xs"><option value="">Selecciona categoría</option>{categories.map((category) => <option key={category.id} value={category.id}>{category.name}</option>)}</select>
          <Button type="button" variant="secondary" className="h-8 px-3 text-xs" disabled={categoryBusy || batchCategoryId === ""} onClick={() => void applyBatchCategory(false)}>Asignar a categoría</Button>
          <Button type="button" variant="ghost" className="h-8 px-3 text-xs" disabled={categoryBusy || batchCategoryId === ""} onClick={() => void applyBatchCategory(true)}>Quitar de categoría</Button>
        </div> : null}
      </div>
      <ThresholdControl value={minViableDiscountPercent} onCommit={onThresholdCommit} />
      <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
        <WishlistSearchInput value={search} onChange={onSearchChange} onCommit={onSearchCommit} onClear={onSearchClear} />
        <WishlistSortControl sorting={sorting} onSortingChange={onSortingChange} />
        {filteredItems.length > 0 ? (
          <label className="flex items-center gap-2 text-xs text-secondary">
            <input
              type="checkbox"
              aria-label="Seleccionar los juegos de esta página"
              checked={pageSelectionState(selectedAppIds, filteredItems.map((item) => item.appId)) === "all"}
              ref={(node) => {
                if (node) {
                  node.indeterminate =
                    pageSelectionState(selectedAppIds, filteredItems.map((item) => item.appId)) === "some";
                }
              }}
              onChange={(event) =>
                setSelectedAppIds((current) =>
                  setAppIds(
                    current,
                    filteredItems.map((item) => item.appId),
                    event.target.checked
                  )
                )
              }
              className="h-3.5 w-3.5 accent-[var(--color-accent)]"
            />
            Seleccionar página
          </label>
        ) : null}
      </div>
      {loading ? (
        <p className="app-card p-5 text-sm text-muted">Cargando...</p>
      ) : tableError ? (
        <Alert variant="danger">{tableError}</Alert>
      ) : filteredItems.length === 0 ? (
        <div className="rounded-[var(--radius-md)] border border-default bg-[var(--color-surface-2)] p-4 text-sm text-muted">
          <p>Ningún juego coincide con los filtros actuales.</p>
          <Button type="button" variant="secondary" className="mt-3 h-8 px-3 text-xs" onClick={onClearFilters}>
            Limpiar filtros
          </Button>
        </div>
      ) : (
        <>
          <ul className="grid items-start gap-4 md:grid-cols-2 xl:grid-cols-4 2xl:grid-cols-5" aria-label="Juegos en la wishlist">
            {filteredItems.map((item) => (
              <WishlistCard
                key={item.appId}
                item={item}
                selected={selectedAppIds.has(item.appId)}
                onToggleSelect={(appId, checked) =>
                  setSelectedAppIds((current) => toggleAppId(current, appId, checked))
                }
                refreshingAppId={refreshingAppId}
                rowErrors={rowErrors}
                minViableDiscountPercent={minViableDiscountPercent}
                clockMs={clockMs}
                onRefresh={onRefresh}
                onEditCategories={(cardItem, trigger) => {
                  categoryTriggerRef.current = trigger;
                  setCategoryItem(cardItem);
                }}
                onAcquire={(cardItem, trigger) => {
                  acquireTriggerRef.current = trigger;
                  setAcquireItem(cardItem);
                }}
                onOpenDetail={(cardItem, trigger) => {
                  detailTriggerRef.current = trigger;
                  setDetailItem(cardItem);
                }}
              />
            ))}
          </ul>
          <p className="text-xs text-muted" aria-live="polite">
            {rangeStart}-{rangeEnd} de {totalItems}
          </p>
          <WishlistPager pagination={pagination} pageCount={pageCount} onPaginationChange={onPaginationChange} />
        </>
      )}
      <CategoryModal item={categoryItem} categories={categories} disabled={categoryBusy} onClose={closeCategoryModal} onSaved={onCategoriesChanged} onItemCategoriesChanged={onItemCategoriesChanged} onError={(message) => { setCategoryFeedback(message); onToast(message, "error"); }} />
      {acquireItem ? (
        <AcquireDialog
          item={acquireItem}
          onClose={closeAcquireDialog}
          onAcquired={(result) => onAcquired(acquireItem, result)}
        />
      ) : null}
      {detailItem ? (
        <DetailModal
          item={detailItem}
          clockMs={clockMs}
          minViableDiscountPercent={minViableDiscountPercent}
          onClose={() => { setDetailItem(null); detailTriggerRef.current?.focus(); }}
        />
      ) : null}
      {selectedAppIds.size > 0 ? (
        <div className="sticky bottom-2 z-10">
          <PackageSummaryBar
            selectedCount={selectedAppIds.size}
            preview={preview}
            loading={previewLoading}
            error={previewError}
            reconciledAppIds={reconciledAppIds}
            onClear={clearSelection}
          />
        </div>
      ) : null}
    </section>
  );
}

export function WishlistClient() {
  const [activeTab, setActiveTab] = useState<"games" | "freshness">("games");
  const [freshnessVisited, setFreshnessVisited] = useState(false);
  const tabs = [
    { id: "games", label: "Mis juegos" },
    { id: "freshness", label: "Estado de actualización de precios" }
  ] as const;
  function selectTab(next: "games" | "freshness") {
    setActiveTab(next);
    if (next === "freshness") setFreshnessVisited(true);
  }
  const { toasts, dismissToast, success, error: toastError } = useToasts();
  const [wishlist, setWishlist] = useState<WishlistResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [tableLoading, setTableLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [tableError, setTableError] = useState<string | null>(null);
  const [syncing, setSyncing] = useState(false);
  const [syncError, setSyncError] = useState<string | null>(null);
  const [report, setReport] = useState<WishlistSyncResponse | null>(null);
  const [refreshingAppId, setRefreshingAppId] = useState<number | null>(null);
  const [rowErrors, setRowErrors] = useState<Readonly<Record<number, string>>>({});
  const router = useRouter();
  const searchParams = useSearchParams();
  // Filters only arrive from an explicit shareable URL; they are never restored from local draft state.
  const initialFilters = useMemo(() => filtersFromUrl(searchParams), [searchParams]);
  const [draftFilters, setDraftFilters] = useState<WishlistFilters>(() => initialFilters);
  const [appliedFilters, setAppliedFilters] = useState<WishlistFilters>(() => initialFilters);
  const [filtersOpen, setFiltersOpen] = useState(() => !hasDefaultFilters(initialFilters));
  const [pagination, setPagination] = useState<PaginationState>(() => ({ pageIndex: Math.max(0, Number(searchParams.get("page") || 1) - 1), pageSize: WISHLIST_PAGE_SIZES.includes(Number(searchParams.get("pageSize"))) ? Number(searchParams.get("pageSize")) : 50 }));
  const [sorting, setSorting] = useState<SortingState>(() => {
    const sort = searchParams.get("sort");
    return (WISHLIST_SORTS as readonly string[]).includes(sort ?? "") ? [{ id: sort as WishlistSort, desc: searchParams.get("direction") === "desc" }] : [];
  });
  const requestRef = useRef(0);
  const hasLoadedRef = useRef(false);
  const appliedFiltersRef = useRef(appliedFilters);
  appliedFiltersRef.current = appliedFilters;

  // El buscador aplica mientras se escribe. La temporización vive en `_lib/wishlist-search.ts` (probada
  // con reloj falso); aquí solo se conectan los temporizadores reales y el estado del componente.
  const commitSearchRef = useRef<(value: string) => void>(() => {});
  const searchSchedulerRef = useRef<ReturnType<typeof createWishlistSearchScheduler> | null>(null);
  if (searchSchedulerRef.current === null) {
    searchSchedulerRef.current = createWishlistSearchScheduler({
      timer: {
        setTimeout: (handler, timeoutMs) => window.setTimeout(handler, timeoutMs),
        clearTimeout: (handle) => window.clearTimeout(handle)
      },
      onCommit: (value) => commitSearchRef.current(value)
    });
  }
  useEffect(() => () => searchSchedulerRef.current?.dispose(), []);

  const wishlistQuery = useMemo<WishlistQuery>(() => ({
    ...queryFilters(appliedFilters),
    page: pagination.pageIndex + 1,
    pageSize: pagination.pageSize,
    sort: (WISHLIST_SORTS as readonly string[]).includes(sorting[0]?.id ?? "") ? sorting[0]?.id as WishlistSort : undefined,
    direction: sorting.length > 0 ? (sorting[0].desc ? "desc" : "asc") : undefined
  }), [appliedFilters, pagination, sorting]);

  const wishlistQueryKey = useMemo(() => JSON.stringify(wishlistQuery), [wishlistQuery]);
  const wishlistQueryRef = useRef(wishlistQuery);
  wishlistQueryRef.current = wishlistQuery;

  const loadWishlist = useCallback(async (query: WishlistQuery, signal?: AbortSignal) => {
    const requestId = ++requestRef.current;
    const initialLoad = !hasLoadedRef.current;
    setTableLoading(true);
    setTableError(null);
    if (initialLoad) {
      setLoading(true);
      setError(null);
    }
    try {
      const result = await getWishlist(query, signal);
      if (requestId === requestRef.current) {
        setWishlist(result);
        hasLoadedRef.current = true;
      }
    } catch (cause) {
      if (requestId === requestRef.current) {
        const message = cause instanceof Error ? cause.message : "No se pudo cargar la wishlist.";
        if (initialLoad) setError(message);
        else setTableError(message);
      }
    } finally {
      if (requestId === requestRef.current) {
        setTableLoading(false);
        if (initialLoad) setLoading(false);
      }
    }
  }, []);

  useEffect(() => {
    const totalPages = wishlist?.totalPages ?? 0;
    setPagination((current) => {
      const maxPageIndex = Math.max(0, totalPages - 1);
      return current.pageIndex > maxPageIndex ? { ...current, pageIndex: maxPageIndex } : current;
    });
  }, [wishlist?.totalPages]);

  // El tamaño de página persiste en localStorage (la misma clave que usaba la tabla): si hay un valor
  // guardado válido, manda sobre el inicial, igual que hacía la hidratación del grid.
  useEffect(() => {
    try {
      const persisted = window.localStorage.getItem(PAGE_SIZE_STORAGE_KEY);
      const parsed = Number(persisted);
      if (persisted && WISHLIST_PAGE_SIZES.includes(parsed)) {
        setPagination((current) =>
          current.pageIndex === 0 && current.pageSize === parsed
            ? current
            : { pageIndex: 0, pageSize: parsed }
        );
      }
    } catch {
      // localStorage bloqueado: se queda el tamaño inicial.
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void loadWishlist(wishlistQueryRef.current, controller.signal);
    return () => controller.abort();
  }, [loadWishlist, wishlistQueryKey]);

  const syncUrl = useCallback((query: WishlistQuery) => {
    const params = serializeWishlistQuery(query);
    router.replace(`/wishlist${params.size ? `?${params.toString()}` : ""}`, { scroll: false });
  }, [router]);

  // Commit en vivo del buscador: cambia solo `search` sobre los filtros ya aplicados (nunca arrastra
  // las ediciones pendientes del panel), reinicia la página y refleja la URL como cualquier filtro.
  const commitSearch = useCallback((value: string) => {
    setDraftFilters((draft) => (draft.search === value ? draft : { ...draft, search: value }));
    const current = appliedFiltersRef.current;
    if (current.search === value) return;
    const next = withAppliedSearch(current, value);
    setAppliedFilters(next);
    setPagination((page) => (page.pageIndex === 0 ? page : { ...page, pageIndex: 0 }));
    const active = wishlistQueryRef.current;
    syncUrl({ ...queryFilters(next), page: 1, pageSize: active.pageSize, sort: active.sort, direction: active.direction });
  }, [syncUrl]);
  commitSearchRef.current = commitSearch;

  const changeSearch = useCallback((value: string) => {
    setDraftFilters((draft) => (draft.search === value ? draft : { ...draft, search: value }));
    // Vaciar el campo es «limpiar la búsqueda aplicada»: se aplica de inmediato, sin esperar el retardo.
    if (value.trim() === "") {
      searchSchedulerRef.current?.clear();
      return;
    }
    searchSchedulerRef.current?.change(value);
  }, []);

  const submitSearch = useCallback((value: string) => {
    searchSchedulerRef.current?.submit(value);
  }, []);

  const clearSearch = useCallback(() => {
    searchSchedulerRef.current?.clear();
  }, []);

  function applyFilters() {
    // Aplicar los filtros del panel también resuelve cualquier búsqueda en vivo que siguiera pendiente.
    searchSchedulerRef.current?.dispose();
    const next = { ...draftFilters, categoryIds: [...draftFilters.categoryIds] };
    setAppliedFilters(next);
    setPagination((current) => ({ ...current, pageIndex: 0 }));
    setFiltersOpen(false);
    syncUrl({ ...queryFilters(next), page: 1, pageSize: pagination.pageSize, sort: wishlistQuery.sort, direction: wishlistQuery.direction });
  }

  function clearFilters() {
    searchSchedulerRef.current?.dispose();
    setDraftFilters(DEFAULT_FILTERS);
    setAppliedFilters(DEFAULT_FILTERS);
    setPagination({ pageIndex: 0, pageSize: 50 });
    setSorting([]);
    setFiltersOpen(false);
    // The empty URL is the canonical all-items state: no implicit page, sort, or filter survives.
    syncUrl({});
  }

  function changeSorting(next: SortingState) {
    const supported = next.filter((sort) => (WISHLIST_SORTS as readonly string[]).includes(sort.id)).slice(0, 1);
    setSorting(supported);
    setPagination((current) => ({ ...current, pageIndex: 0 }));
    syncUrl({ ...queryFilters(appliedFilters), page: 1, pageSize: pagination.pageSize, sort: supported[0]?.id as WishlistQuery["sort"], direction: supported.length ? (supported[0].desc ? "desc" : "asc") : undefined });
  }

  function changePagination(next: PaginationState) {
    setPagination(next);
    try {
      window.localStorage.setItem(PAGE_SIZE_STORAGE_KEY, String(next.pageSize));
    } catch {
      // localStorage lleno o bloqueado: la lista sigue funcionando en memoria.
    }
    syncUrl({ ...queryFilters(appliedFilters), page: next.pageIndex + 1, pageSize: next.pageSize, sort: wishlistQuery.sort, direction: wishlistQuery.direction });
  }


  // Sincronizar la lista no vuelve a `loading`: la lista ya cargada se queda en pantalla mientras corre.
  async function runSync() {
    if (syncing) return;
    setSyncing(true);
    setSyncError(null);
    setReport(null);
    const controller = new AbortController();
    try {
      setReport(await syncWishlist(controller.signal));
      try {
        setWishlist(await getWishlist(wishlistQuery, controller.signal));
      } catch {
        // La sincronización ya terminó: no se borra el reporte, solo se dice que faltó recargar.
        setSyncError("La sincronización terminó, pero no se pudo recargar la lista.");
      }
    } catch (cause) {
      setSyncError(cause instanceof Error ? cause.message : "No se pudo sincronizar la wishlist.");
    } finally {
      controller.abort();
      setSyncing(false);
    }
  }

  // Refresca un solo juego (Steam + ITAD + gg.deals) con el endpoint del detalle. Al terminar se recarga
  // la lista: es un cambio de estado, no una navegación, así que el scroll se queda donde estaba.
  async function refreshItem(item: WishlistItem) {
    if (refreshingAppId !== null) return;
    setRefreshingAppId(item.appId);
    setRowErrors((current) => withoutRowError(current, item.appId));
    try {
      await refreshSteamGame(item.appId);
    } catch (cause) {
      setRowErrors((current) => ({ ...current, [item.appId]: rowRefreshError(cause) }));
      setRefreshingAppId(null);
      return;
    }

    try {
      setWishlist(await getWishlist(wishlistQuery));
    } catch {
      setSyncError("Los precios se actualizaron, pero no se pudo recargar la lista. Recarga la página para verlos.");
    } finally {
      setRefreshingAppId(null);
    }
  }

  // Alta desde la wishlist: el diálogo ya muestra el feedback que devolvió el servidor (alta o «ya estaba»).
  // Aquí solo se recarga con los mismos filtros, orden y página: es un refresco, no una navegación, así que
  // el scroll se queda donde estaba.
  async function reloadAfterAcquire() {
    try {
      setWishlist(await getWishlist(wishlistQuery));
    } catch {
      setSyncError("El juego se añadió a tu biblioteca, pero no se pudo recargar la wishlist. Recarga la página para verlo.");
    }
  }

  // El umbral es del backend: se guarda con el PUT y el estado local solo se actualiza con el valor
  // confirmado. Si falla, el error lo muestra el control y el valor vigente no cambia.
  const updateItemCategories = useCallback((appId: number, categoryIds: readonly number[]) => {
    setWishlist((current) => {
      if (!current) return current;
      const selected = new Set(categoryIds);
      const oldItem = current.items.find((item) => item.appId === appId);
      if (!oldItem) return current;
      const oldIds = new Set(oldItem.categories.map((category) => category.id));
      const categories = current.categories.map((category) => ({
        ...category,
        itemCount: category.itemCount + (selected.has(category.id) ? (oldIds.has(category.id) ? 0 : 1) : (oldIds.has(category.id) ? -1 : 0))
      }));
      const items = current.items.map((item) => item.appId === appId ? { ...item, categories: categories.filter((category) => selected.has(category.id)) } : item);
      return { ...current, items, categories };
    });
  }, []);

  const updateBatchCategories = useCallback((categoryId: number, appIds: readonly number[], remove: boolean) => {
    setWishlist((current) => {
      if (!current) return current;
      const ids = new Set(appIds);
      const category = current.categories.find((candidate) => candidate.id === categoryId);
      if (!category) return current;
      let delta = 0;
      const items = current.items.map((item) => {
        if (!ids.has(item.appId)) return item;
        const has = item.categories.some((candidate) => candidate.id === categoryId);
        if (remove ? !has : has) return item;
        delta += remove ? -1 : 1;
        return { ...item, categories: remove ? item.categories.filter((candidate) => candidate.id !== categoryId) : [...item.categories, category].sort((a, b) => a.name.localeCompare(b.name, "es-MX")) };
      });
      return { ...current, items, categories: current.categories.map((candidate) => candidate.id === categoryId ? { ...candidate, itemCount: Math.max(0, candidate.itemCount + delta) } : candidate) };
    });
  }, []);

  async function updateThreshold(next: number) {
    const saved = await updateWishlistPreferences(next);
    setWishlist((current) => (current ? { ...current, minViableDiscountPercent: saved } : current));
  }

  if (loading) return <p className="app-card p-5 text-sm text-muted">Cargando...</p>;

  if (error || !wishlist) {
    return (
      <div className="space-y-3">
        <Alert variant="danger">{error ?? "No se pudo cargar la wishlist."}</Alert>
        <Button type="button" variant="secondary" onClick={() => void loadWishlist(wishlistQuery)}>
          Reintentar
        </Button>
      </div>
    );
  }

  const items = wishlist.items;
  const syncedDisplay = formatDateTime(wishlist.syncedAt);
  const syncingAllowed = wishlist.state !== "no_steam_id";

  return (
    <div className="space-y-4">
      <ToastStack toasts={toasts} onDismiss={dismissToast} />
      <div role="tablist" aria-label="Secciones de wishlist" className="flex flex-wrap gap-2" onKeyDown={(event) => {
        let next: "games" | "freshness";
        if (event.key === "ArrowLeft" || event.key === "ArrowRight") next = activeTab === "games" ? "freshness" : "games";
        else if (event.key === "Home") next = "games";
        else if (event.key === "End") next = "freshness";
        else return;
        event.preventDefault();
        selectTab(next);
        document.getElementById(`wishlist-tab-${next}`)?.focus();
      }}>
        {tabs.map((tab) => <button key={tab.id} type="button" role="tab" id={`wishlist-tab-${tab.id}`} aria-selected={activeTab === tab.id} aria-controls={`wishlist-panel-${tab.id}`} tabIndex={activeTab === tab.id ? 0 : -1} onClick={() => selectTab(tab.id)} className={cn(
          "tabler-badge rounded border px-3 py-2 text-sm font-semibold focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[color:var(--color-border-focus)]",
          tab.id === "games" ? "tabler-badge-info" : "tabler-badge-success",
          activeTab === tab.id ? "ring-2 ring-current" : "opacity-70 hover:opacity-100"
        )}>{tab.label}</button>)}
      </div>
      <div role="tabpanel" id="wishlist-panel-games" aria-labelledby="wishlist-tab-games" hidden={activeTab !== "games"} tabIndex={0} className="space-y-4">
      <section className="app-card-accent space-y-4 p-5" aria-labelledby="wishlist-summary-heading">
        <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
          <div className="space-y-1">
            <p className="text-xs font-semibold uppercase tracking-widest text-muted">Sincronización</p>
            <h2 id="wishlist-summary-heading" className="text-xl font-semibold tracking-tight text-primary">
              Wishlist de Steam
            </h2>
            <p className="text-xs text-muted">
              La sincronización importa tu wishlist de Steam: añade los juegos nuevos y trae de Steam los
              que todavía no tenían ficha local, con su prioridad y su fecha de alta. No actualiza precios
              de ofertas (ITAD y gg.deals): eso es el botón «Sincronizar» de cada juego, además de la
              actualización diaria.
            </p>
          </div>
          <div className="flex flex-col items-start gap-1 sm:items-end">
            {syncingAllowed ? (
              <Button
                type="button"
                variant="secondary"
                className="w-full sm:w-auto"
                loading={syncing}
                loadingText="Sincronizando..."
                onClick={() => void runSync()}
              >
                Sincronizar ahora
              </Button>
            ) : null}
            <span className="text-xs text-muted" aria-live="polite">
              {syncing ? "Consultando la wishlist de Steam..." : ""}
            </span>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          {wishlist.state === "ok" ? (
            <span className="tabler-badge tabler-badge-muted">
              {wishlist.totalItems === 1 ? "1 juego" : `${wishlist.totalItems} juegos`}
            </span>
          ) : null}
          {syncedDisplay ? (
            <span className="tabler-badge tabler-badge-info">Última sincronización {syncedDisplay}</span>
          ) : (
            <span className="tabler-badge tabler-badge-warning">Sin fecha de sincronización</span>
          )}
        </div>

        {syncError ? <Alert variant="danger">{syncError}</Alert> : null}
        {report ? <SyncReport report={report} /> : null}
      </section>

      <StateNotice state={wishlist.state} />

      {wishlist.state === "ok" && wishlist.totalItems === 0 && hasDefaultFilters(appliedFilters) ? (
        <div className="app-card space-y-1 p-5">
          <p className="text-sm font-semibold text-primary">Tu wishlist de Steam está vacía.</p>
          <p className="text-sm text-muted">
            No hay juegos que seguir todavía. Añade juegos a tu wishlist en Steam y vuelve a sincronizar.
          </p>
        </div>
      ) : null}

      {items.length > 0 || wishlist.totalItems > 0 || !hasDefaultFilters(appliedFilters) ? (
        <WishlistItems
          items={items}
          categories={wishlist.categories}
          onToast={(message, variant) => (variant === "success" ? success(message) : toastError(message))}
          onAcquired={() => void reloadAfterAcquire()}
          onItemCategoriesChanged={updateItemCategories}
          onBatchCategoriesChanged={updateBatchCategories}
          onCategoriesChanged={(created) => {
            if (created === undefined) return;
            setWishlist((current) => current === null ? current : {
              ...current,
              categories: [...current.categories, created].sort((left, right) => left.name.localeCompare(right.name, "es-MX"))
            });
          }}
          refreshingAppId={refreshingAppId}
          rowErrors={rowErrors}
          minViableDiscountPercent={wishlist.minViableDiscountPercent}
          onThresholdCommit={updateThreshold}
          onRefresh={(item) => void refreshItem(item)}
          search={draftFilters.search}
          onSearchChange={changeSearch}
          onSearchCommit={submitSearch}
          onSearchClear={clearSearch}
          pagination={pagination}
          onPaginationChange={changePagination}
          sorting={sorting}
          onSortingChange={changeSorting}
          totalItems={wishlist.totalItems}
          loading={tableLoading}
          tableError={tableError}
          draftFilters={draftFilters}
          onDraftFiltersChange={setDraftFilters}
          filtersOpen={filtersOpen}
          onFiltersOpenChange={setFiltersOpen}
          onApplyFilters={applyFilters}
          onClearFilters={clearFilters}
        />
      ) : null}
      </div>
      <div role="tabpanel" id="wishlist-panel-freshness" aria-labelledby="wishlist-tab-freshness" hidden={activeTab !== "freshness"} tabIndex={0}>
        {freshnessVisited ? <CatalogFreshnessPanel /> : null}
      </div>
    </div>
  );
}
