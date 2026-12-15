// Dominios del catálogo de Jobs: agrupan los ocho jobs registrados en las pestañas de la página.
// Módulo puro y sin imports a propósito: `node --test` lo ejecuta directamente (Node quita los tipos) y no
// arrastra React ni el contrato del BFF.

/** Las cuatro pestañas de catálogo, en el orden en que se pintan. */
export const JOB_DOMAINS = ["runs", "prices", "bundles", "notifications"] as const;

export type JobDomain = (typeof JOB_DOMAINS)[number];

export const JOB_DOMAIN_LABELS: Record<JobDomain, string> = {
  runs: "Ejecuciones",
  prices: "Precios",
  bundles: "Bundles",
  notifications: "Notificaciones"
};

// La tabla es fija: los ocho jobs usan siete prefijos distintos (`wishlist`, `catalog`, `fx`, `deals`,
// `bundles` ×2, `ntfy`, `jobs`), así que el prefijo no se puede parsear para deducir el dominio.
const JOB_DOMAIN_BY_KEY: Record<string, JobDomain> = {
  "wishlist.sync": "prices",
  "catalog.prices-refresh": "prices",
  "fx.rate-refresh": "prices",
  "deals.global-sync": "prices",
  "bundles.global-sync": "bundles",
  "bundles.ggdeals-sync": "bundles",
  "ntfy.alerts": "notifications",
  "jobs.purge": "runs"
};

/**
 * Dominio de un job del catálogo. Un job que el servidor registre y esta tabla no conozca cae en `runs`,
 * nunca desaparece: el contrato del catálogo (`lib/contracts/jobs.ts`) exige que todo job registrado siga
 * listado con su motivo de deshabilitado. Un job nuevo en la pestaña equivocada se tolera; que se pierda, no.
 */
export function jobDomain(job: string): JobDomain {
  return JOB_DOMAIN_BY_KEY[job] ?? "runs";
}
