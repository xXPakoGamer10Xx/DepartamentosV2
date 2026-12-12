-- La bitácora del MCP registra cada consulta (accion 'consulta', tabla 'mcp', sin registro_id).
ALTER TABLE auditoria DROP CONSTRAINT IF EXISTS auditoria_accion_check;
ALTER TABLE auditoria ADD CONSTRAINT auditoria_accion_check CHECK (accion IN ('crear', 'editar', 'eliminar', 'consulta'));
