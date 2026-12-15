import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

// La página de Jobs agrupa el catálogo por dominio en tres pestañas nuevas entre «Ejecuciones» y
// «Diagnóstico de sincronización». estas comprobaciones estructurales fijan los ids literales de cada panel
// y su `hidden`, que es lo que enlazan `aria-controls` y el manejador de teclado.
const client = new URL("../app/jobs/jobs-client.tsx", import.meta.url);
const domains = new URL("../app/jobs/_lib/job-domains.ts", import.meta.url);
const read = () => readFile(client, "utf8");

test("jobs exposes one literal panel id and hidden flag per tab", async () => {
  const source = await read();
  for (const token of ["runs", "prices", "bundles", "notifications", "diagnostics"]) {
    assert.ok(source.includes(`id="jobs-panel-${token}"`), `falta el panel ${token}`);
    assert.ok(source.includes(`hidden={activeTab !== "${token}"}`), `falta el hidden de ${token}`);
  }
});

test("the three new domain tabs carry their labels", async () => {
  // Las etiquetas viven en el módulo del mapa y el cliente las hereda con un spread: el test las busca
  // donde están escritas, no en el componente, para que renombrar una pestaña toque un solo archivo.
  const source = await readFile(domains, "utf8");
  for (const label of ["Precios", "Bundles", "Notificaciones"]) {
    assert.ok(source.includes(`"${label}"`), `falta la etiqueta ${label}`);
  }
  const clientSource = await read();
  assert.ok(clientSource.includes("...JOB_DOMAIN_LABELS"), "las etiquetas de dominio deben heredarse del módulo");
});

test("each catalog instance gets its own heading id", async () => {
  const source = await read();
  for (const token of ["runs", "prices", "bundles", "notifications"]) {
    assert.ok(source.includes(`jobs-catalog-heading-${token}`), `falta el encabezado del catálogo de ${token}`);
  }
});
