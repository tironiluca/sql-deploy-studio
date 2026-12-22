export const parameterTypes = ['Int', 'BigInt', 'Decimal', 'Bit', 'NVarChar', 'UniqueIdentifier', 'DateTime2']

const examples: Record<string, string> = { Decimal: '1234.5', Bit: 'true or false', DateTime2: '2026-12-31T23:59:00' }

// The API refuses values such as "1,5" or "03/04/2026", so show the accepted form.
export function parameterExample(type: string): string | undefined {
  return examples[type]
}
