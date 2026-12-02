---
fecha: 2026-11-16
tarea: T-001
titulo_tarea: Informe trimestral para Ana Morales
cliente: Ana Morales
proyecto: Portal de facturación
sesion_claude: 7c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f
---
# Informe trimestral: ajuste del punto A

## Qué se pidió

Ana Morales pidió que el punto A del informe trimestral mostrara la conciliación de facturas por semana y no solo el total del trimestre, porque su equipo revisa los pagos cada lunes. Los requisitos están en `documentos/requisitos-informe.md`.

## Qué se hizo

En el punto A se reemplazó la tabla manual de conciliación por una tabla generada desde el portal, con una fila por semana y tres columnas: facturado, cobrado y diferencia. También se añadió una nota al pie con las 12 facturas que quedaron sin conciliar. El resultado está en `entregables/informe-trimestral-v2.pdf`, página 1.

## Por qué

La tabla manual se armaba copiando datos de dos hojas de cálculo y en el trimestre anterior tuvo un error de suma de 4.300 dólares. Al generarla desde el portal, las cifras salen de la misma fuente que usa contabilidad y el informe se puede repetir cada trimestre sin trabajo manual.
