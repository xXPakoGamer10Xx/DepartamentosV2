-- Fecha desde la que se cobra renta cuando difiere del inicio del contrato (p. ej. entra en noviembre,
-- paga el depósito y la renta empieza en diciembre). Nulo = la renta corre desde fecha_inicio.
ALTER TABLE inquilinos ADD COLUMN IF NOT EXISTS renta_desde DATE;
