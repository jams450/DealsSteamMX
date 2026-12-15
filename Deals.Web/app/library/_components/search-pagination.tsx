"use client";

import { Button } from "@/components/ui/button";

// Paginación de resultados de IGDB. El proveedor no publica un total: «Siguiente» se apaga cuando la
// página actual no trajo una fila extra, y «Anterior» cuando ya estamos en la primera.
export function SearchPagination({ page, hasMore, busy, onPage }: {
  readonly page: number;
  readonly hasMore: boolean;
  readonly busy: boolean;
  readonly onPage: (page: number) => void;
}) {
  return (
    <div className="flex flex-wrap items-center gap-2" aria-label="Paginación de resultados de IGDB">
      <Button type="button" variant="secondary" className="h-8 px-2 text-xs" disabled={busy || page <= 1} onClick={() => onPage(page - 1)}>
        Anterior
      </Button>
      <span className="text-xs text-muted">Página {page}</span>
      <Button type="button" variant="secondary" className="h-8 px-2 text-xs" disabled={busy || !hasMore} onClick={() => onPage(page + 1)}>
        Siguiente
      </Button>
    </div>
  );
}
