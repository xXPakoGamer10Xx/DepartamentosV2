import { useMutation } from '@tanstack/react-query'
import { Check, Copy, KeyRound, ShieldCheck, Sparkles } from 'lucide-react'
import { useState } from 'react'
import { Button } from '../components/ui/Button'
import { Card } from '../components/ui/Card'
import { PageHeader } from '../components/ui/PageHeader'
import { useToast } from '../components/ui/Toast'
import { api } from '../lib/api'
import { useAuth } from '../lib/auth'

function Copiable({ titulo, texto }: { titulo: string; texto: string }) {
  const toast = useToast()
  const [ok, setOk] = useState(false)
  const copiar = async () => {
    try { await navigator.clipboard.writeText(texto); setOk(true); setTimeout(() => setOk(false), 2000) }
    catch { toast('No se pudo copiar; selecciónalo manualmente', 'error') }
  }
  return (
    <div className="space-y-1.5">
      <div className="flex items-center justify-between gap-2">
        <span className="text-sm font-semibold">{titulo}</span>
        <button type="button" onClick={() => void copiar()} className="inline-flex items-center gap-1.5 rounded-lg px-2.5 py-1 text-xs font-semibold text-primary hover:bg-hover">
          {ok ? <Check className="size-3.5" aria-hidden="true" /> : <Copy className="size-3.5" aria-hidden="true" />}{ok ? 'Copiado' : 'Copiar'}
        </button>
      </div>
      <pre className="overflow-x-auto whitespace-pre-wrap break-all rounded-xl bg-hover p-3 text-xs">{texto}</pre>
    </div>
  )
}

/** Cada persona genera su propio token MCP (solo lectura) y lo conecta a su asistente de IA. */
export default function ConectarIA() {
  const { user } = useAuth()
  const toast = useToast()
  const generar = useMutation({
    mutationFn: async () => (await api.crearTokenMcp()).data,
    onError: e => toast(e instanceof Error ? e.message : 'No se pudo generar el token', 'error'),
  })
  const token = generar.data?.token
  const url = `${window.location.origin}/mcp`
  const header = `Authorization: Bearer ${token ?? '<tu token>'}`

  return (
    <div className="mx-auto max-w-3xl space-y-6">
      <PageHeader title="Conectar con IA" subtitle="Pregúntale a Claude, ChatGPT o Gemini por tus datos de la app" />

      <Card className="space-y-3">
        <div className="flex items-start gap-3">
          <span className="grid size-10 shrink-0 place-items-center rounded-xl bg-primary-soft text-primary"><ShieldCheck className="size-5" aria-hidden="true" /></span>
          <div className="space-y-1 text-sm text-fg-2">
            <p><b className="text-fg">Solo lectura.</b> El asistente puede consultar, nunca modificar nada.</p>
            <p>Ve únicamente lo que <b className="text-fg">{user?.nombre_completo ?? 'tu cuenta'}</b> puede ver en la app, según tu rol y permisos.</p>
            <p>El token vale 90 días. Si lo pierdes o sospechas que alguien lo tiene, cambia tu contraseña: todos tus tokens dejan de funcionar.</p>
          </div>
        </div>
      </Card>

      <Card className="space-y-4">
        <div>
          <h2 className="font-bold">Gemini, ChatGPT o Claude.ai</h2>
          <p className="text-sm text-fg-2">Es lo más fácil: agrega un conector personalizado, pega esta dirección y, cuando te lo pida, inicia sesión con tu correo y contraseña de NethRent. No necesitas ningún token.</p>
        </div>
        <Copiable titulo="URL del servidor MCP" texto={url} />
        <ol className="list-decimal space-y-1 pl-5 text-xs text-muted">
          <li>Gemini: Conectores → Personalizada. ChatGPT: Ajustes → Conectores. Claude.ai: Ajustes → Conectores → Agregar conector personalizado.</li>
          <li>Pega la URL y continúa; se abre una página de NethRent para iniciar sesión.</li>
          <li>Acepta y listo: ya puedes preguntarle por tus rentas y pagos.</li>
        </ol>
      </Card>

      <Card className="space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div><h2 className="font-bold">Avanzado: token personal</h2><p className="text-sm text-fg-2">Para Claude Code u otros clientes que usan un encabezado. Se muestra una sola vez; no queda guardado en la app.</p></div>
          <Button icon={<KeyRound className="size-4" />} loading={generar.isPending} onClick={() => generar.mutate()}>{token ? 'Generar otro' : 'Generar mi token'}</Button>
        </div>

        {token && (
          <div className="space-y-5 border-t border-line pt-4">
            <Copiable titulo="Token" texto={token} />
            <p className="flex items-center gap-2 text-sm font-bold"><Sparkles className="size-4 text-primary" aria-hidden="true" /> Cómo conectarlo</p>
            <Copiable titulo="Claude Code" texto={`claude mcp add --transport http depas ${url} --header "${header}"`} />
            <Copiable titulo="Claude Desktop (u otro cliente que solo use stdio)" texto={`npx mcp-remote ${url} --header "${header}"`} />
          </div>
        )}
      </Card>
    </div>
  )
}
