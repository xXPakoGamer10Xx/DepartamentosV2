import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { Button } from '../../components/ui/Button'
import { Input } from '../../components/ui/Input'
import { Modal } from '../../components/ui/Modal'
import { useToast } from '../../components/ui/Toast'
import { api } from '../../lib/api'
import { sumarMeses } from '../../lib/fecha'
import { fecha, money, num } from '../../lib/format'
import { numberToWords } from '../../lib/numberToWords'

/**
 * Renueva el contrato: solo extiende el término (y opcionalmente cambia la renta).
 * No toca la fecha de inicio ni los pagos, así el historial y los adeudos siguen intactos.
 */
export function RenovarContratoModal({ open, onClose, inquilino }: {
  open: boolean; onClose: () => void
  inquilino: { id: string; fecha_termino: string; renta: string | number }
}) {
  const toast = useToast()
  const qc = useQueryClient()
  const termino = inquilino.fecha_termino.slice(0, 10)
  const [nuevoTermino, setNuevoTermino] = useState(() => sumarMeses(termino, 12))
  const [renta, setRenta] = useState(() => String(num(inquilino.renta)))

  const rentaNum = Number(renta)
  const rentaValida = Number.isFinite(rentaNum) && rentaNum > 0
  const terminoValido = /^\d{4}-\d{2}-\d{2}$/.test(nuevoTermino) && nuevoTermino > termino
  const cambiaRenta = rentaValida && rentaNum !== num(inquilino.renta)

  const renovar = useMutation({
    mutationFn: () => api.updateInquilino(inquilino.id, {
      fecha_termino: nuevoTermino,
      ...(cambiaRenta ? { renta: rentaNum, renta_letra: numberToWords(rentaNum) } : {}),
    }),
    onSuccess: () => {
      toast('Contrato renovado', 'success')
      for (const k of ['inquilino', 'inquilinos', 'departamentos', 'saldo']) void qc.invalidateQueries({ queryKey: [k] })
      onClose()
    },
    onError: e => toast(e instanceof Error ? e.message : 'No se pudo renovar el contrato', 'error'),
  })

  return (
    <Modal open={open} title="Renovar contrato" onClose={onClose}>
      <form className="space-y-4" onSubmit={e => { e.preventDefault(); if (terminoValido && rentaValida) renovar.mutate() }}>
        <p className="text-sm text-fg-2">El contrato actual termina el <b>{fecha(termino)}</b>. Se extiende sin tocar los pagos ya registrados ni los adeudos.</p>
        <Input label="Nuevo término del contrato" type="date" value={nuevoTermino} min={termino} onChange={e => setNuevoTermino(e.target.value)}
          error={!terminoValido ? 'Debe ser posterior al término actual' : undefined} />
        <Input label="Renta mensual" type="number" inputMode="decimal" min={1} step="0.01" value={renta} onChange={e => setRenta(e.target.value)}
          hint={cambiaRenta ? `Cambia de ${money(inquilino.renta)} a ${money(rentaNum)}: aplica al mes actual y los siguientes sin pagar.` : 'Déjala igual si no cambia.'} />
        <div className="grid grid-cols-2 gap-2.5 pt-1">
          <Button type="button" variant="secondary" onClick={onClose} disabled={renovar.isPending}>Cancelar</Button>
          <Button type="submit" loading={renovar.isPending} disabled={!terminoValido || !rentaValida}>Renovar</Button>
        </div>
      </form>
    </Modal>
  )
}
