"""Genera los PDF del proyecto ficticio (texto extraíble, sin dependencias externas).

Uso:  python ejemplos/herramientas/crear-pdf.py
Los PDF ya están en el repositorio; este script solo hace falta si se quiere cambiar su contenido.
"""
import os

def pdf(pages):
    objs = []
    def add(body):
        objs.append(body)
        return len(objs)
    font = add(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
    pages_id = len(objs) + 1 + 2 * len(pages)
    kids = []
    for lines in pages:
        out = ["BT", "/F1 12 Tf", "72 760 Td", "16 TL"]
        for line in lines:
            esc = line.replace("\\", "\\\\").replace("(", "\\(").replace(")", "\\)")
            out.append("(%s) Tj T*" % esc)
        out.append("ET")
        stream = "\n".join(out).encode("cp1252")
        content = add(b"<< /Length %d >>\nstream\n" % len(stream) + stream + b"\nendstream")
        page = add(("<< /Type /Page /Parent %d 0 R /MediaBox [0 0 612 792] /Contents %d 0 R "
                    "/Resources << /Font << /F1 %d 0 R >> >> >>" % (pages_id, content, font)).encode())
        kids.append(page)
    assert add(("<< /Type /Pages /Kids [%s] /Count %d >>" % (" ".join("%d 0 R" % k for k in kids), len(kids))).encode()) == pages_id
    catalog = add(("<< /Type /Catalog /Pages %d 0 R >>" % pages_id).encode())
    data = b"%PDF-1.4\n%\xe2\xe3\xcf\xd3\n"
    offsets = []
    for i, body in enumerate(objs, 1):
        offsets.append(len(data))
        data += b"%d 0 obj\n" % i + body + b"\nendobj\n"
    xref = len(data)
    data += b"xref\n0 %d\n" % (len(objs) + 1) + b"0000000000 65535 f \n"
    for off in offsets:
        data += b"%010d 00000 n \n" % off
    data += ("trailer\n<< /Size %d /Root %d 0 R >>\nstartxref\n%d\n%%%%EOF\n" % (len(objs) + 1, catalog, xref)).encode()
    return data

base = os.path.join(os.path.dirname(__file__), "..", "proyecto-ficticio")

informe = [
    ["Informe trimestral - Distribuidora Río Claro (ejemplo ficticio)", "",
     "Punto A: conciliación de facturas", "",
     "La conciliación se genera desde el portal, con una fila por semana.",
     "Total facturado en el trimestre: 412.800 dólares.",
     "Total cobrado en el trimestre: 398.150 dólares.",
     "Diferencia: 14.650 dólares, repartida en 12 facturas sin conciliar."],
    ["Punto B: calendario de migración", "",
     "Fase 1: clientes minoristas, completada en octubre.",
     "Fase 2: clientes corporativos, en curso durante noviembre.",
     "Fase 3: clientes mayoristas, prevista para diciembre.",
     "La fecha de corte del sistema antiguo queda en diciembre."],
    ["Punto C: tablero de morosidad", "",
     "Clientes con 0 a 30 días de atraso: 41.",
     "Clientes con 31 a 60 días de atraso: 9.",
     "Clientes con más de 60 días de atraso: 4.",
     "Los cuatro clientes con más de 60 días concentran 22.300 dólares."],
]
politica = [
    ["Política de cobros de Distribuidora Río Claro (ejemplo ficticio)", "",
     "1. Las facturas vencen a los 30 días de su emisión.",
     "2. A los 31 días se envía un recordatorio automático desde el portal.",
     "3. A los 60 días la cuenta pasa a gestión de cobro y se suspende el crédito."],
    ["4. Los descuentos por pronto pago se aplican si se paga en 10 días o menos.",
     "5. Las notas de crédito requieren la aprobación de la gerencia financiera."],
]
with open(os.path.join(base, "entregables", "informe-trimestral-v2.pdf"), "wb") as f:
    f.write(pdf(informe))
with open(os.path.join(base, "documentos", "politica-de-cobros.pdf"), "wb") as f:
    f.write(pdf(politica))
print("PDF generados")
