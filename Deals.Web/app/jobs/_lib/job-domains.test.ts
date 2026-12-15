// Dominios del catálogo de Jobs: agrupan los ocho jobs registrados en las pestañas de la página.
// Módulo puro y sin imports a propósito: `node --test` lo ejecuta directamente (Node quita los tipos) y no
// arrastra React ni el contrato del BFF. Se ejecuta con `node --test app/jobs/_lib/job-domains.test.ts`.
import test from "node:test";
import assert from "node:assert/strict";
import { JOB_DOMAIN_LABELS, JOB_DOMAINS, jobDomain } from "./job-domains.ts";

// La tabla es fija: los ocho jobs usan siete prefijos distintos, así que el prefijo no se puede parsear.
const EXPECTED = {
  "wishlist.sync": "prices",
  "catalog.prices-refresh": "prices",
  "fx.rate-refresh": "prices",
  "deals.global-sync": "prices",
  "bundles.global-sync": "bundles",
  "bundles.ggdeals-sync": "bundles",
  "ntfy.alerts": "notifications",
  "jobs.purge": "runs"
} as const;

test("each registered job maps to its fixed domain", () => {
  for (const [job, domain] of Object.entries(EXPECTED)) {
    assert.equal(jobDomain(job), domain, `${job} cayó en el dominio equivocado`);
  }
});

test("the four catalog domains are declared in tab order", () => {
  assert.deepEqual([...JOB_DOMAINS], ["runs", "prices", "bundles", "notifications"]);
});

// Un job que el servidor registre y esta tabla no conozca cae en `runs`, nunca desaparece: el contrato del
// catálogo (`lib/contracts/jobs.ts`) exige que todo job registrado siga listado con su motivo de
// deshabilitado. Un job nuevo en la pestaña equivocada se tolera; que se pierda, no.
test("an unknown job key falls into runs instead of disappearing", () => {
  assert.equal(jobDomain("algo.nuevo-sync"), "runs");
});

test("every catalog domain has at least one job in the table", () => {
  for (const domain of JOB_DOMAINS) {
    const jobs = Object.entries(EXPECTED).filter(([, value]) => value === domain);
    assert.ok(jobs.length > 0, `${domain} no tiene ningún job en la tabla`);
    assert.ok(jobs.some(([job]) => jobDomain(job) === domain), `${domain} no se alcanza con jobDomain`);
  }
});

test("JOB_DOMAIN_LABELS labels every catalog domain", () => {
  for (const domain of JOB_DOMAINS) {
    const label = JOB_DOMAIN_LABELS[domain];
    assert.equal(typeof label, "string");
    assert.ok(label.trim().length > 0, `${domain} no tiene etiqueta`);
  }
});
