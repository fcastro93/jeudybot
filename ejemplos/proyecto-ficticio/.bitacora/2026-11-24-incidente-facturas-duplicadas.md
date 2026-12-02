---
fecha: 2026-11-24
tarea: T-002
titulo_tarea: Corregir facturas duplicadas al importar lotes
cliente: Ana Morales
proyecto: Portal de facturación
incidente: INC-204
---
# INC-204: facturas duplicadas al importar el lote de noviembre

## Qué se pidió

Marta Solís reportó que al importar el lote de noviembre aparecieron 37 facturas duplicadas en el portal. Se pidió encontrar la causa y evitar que vuelva a pasar.

## Qué se hizo

Se añadió una validación que rechaza una factura si ya existe otra con el mismo número y el mismo proveedor. Se preparó un listado de las 37 facturas afectadas en `entregables/resumen-incidente-inc-204.md` y se desactivó temporalmente la importación manual.

## Por qué

La importación manual no comprobaba duplicados porque suponía que cada lote se cargaba una sola vez; en noviembre el lote se cargó dos veces por un reintento tras un corte de red. Se desactivó la importación manual porque es la única vía que no pasa por la validación nueva.
