import { describe, expect, it } from 'vitest'
import { sumarMeses } from './fecha'

describe('sumarMeses', () => {
  it('suma un año', () => expect(sumarMeses('2027-12-14', 12)).toBe('2028-12-14'))
  it('ajusta al último día del mes', () => expect(sumarMeses('2027-01-31', 1)).toBe('2027-02-28'))
  it('año bisiesto', () => expect(sumarMeses('2027-02-28', 12)).toBe('2028-02-28'))
})
