import type { SchemaCompareOptions } from '../api'

type Props = {
  options: SchemaCompareOptions
  setOptions: (update: (current: SchemaCompareOptions) => SchemaCompareOptions) => void
}

export default function SchemaCompareOptionsFields({ options, setOptions }: Props) {
  return <div className="schema-option-list">
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreCase} onChange={event => setOptions(current => ({...current, ignoreCase:event.target.checked}))} /> Ignore identifier and keyword case</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreWhitespace} onChange={event => setOptions(current => ({...current, ignoreWhitespace:event.target.checked}))} /> Ignore formatting whitespace</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreComments} onChange={event => setOptions(current => ({...current, ignoreComments:event.target.checked}))} /> Ignore SQL comments</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreIdentifierDelimiters} onChange={event => setOptions(current => ({...current, ignoreIdentifierDelimiters:event.target.checked}))} /> Ignore identifier delimiters (<span className="kbd">[name]</span>)</label>
    <label className="schema-toggle schema-default-schema"><input type="checkbox" checked={options.ignoreDefaultSchemaQualifiers} onChange={event => setOptions(current => ({...current, ignoreDefaultSchemaQualifiers:event.target.checked}))} /> Ignore <input className="input" value={options.defaultSchema} disabled={!options.ignoreDefaultSchemaQualifiers} onChange={event => setOptions(current => ({...current, defaultSchema:event.target.value}))} aria-label="Default schema name" /> qualifiers in definitions</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreColumnCollation} onChange={event => setOptions(current => ({...current, ignoreColumnCollation:event.target.checked}))} /> Ignore <span className="kbd">COLLATE</span> clauses</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreIdentitySeed} onChange={event => setOptions(current => ({...current, ignoreIdentitySeed:event.target.checked}))} /> Ignore identity seed values</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreIncrement} onChange={event => setOptions(current => ({...current, ignoreIncrement:event.target.checked}))} /> Ignore identity increment values</label>
    <label className="schema-toggle"><input type="checkbox" checked={!!options.ignoreCheckConstraintValueOrder} onChange={event => setOptions(current => ({...current, ignoreCheckConstraintValueOrder:event.target.checked}))} /> Ignore order of CHECK allowed values (OR / IN)</label>
    <label className="schema-toggle" title="A different column order counts as a difference, and the update script rebuilds the table through a temporary copy to put its columns in the source order."><input type="checkbox" checked={!!options.matchSourceColumnOrder} onChange={event => setOptions(current => ({...current, matchSourceColumnOrder:event.target.checked}))} /> Match source column order</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreWithNocheckOnCheckConstraints} onChange={event => setOptions(current => ({...current, ignoreWithNocheckOnCheckConstraints:event.target.checked}))} /> Ignore untrusted (<span className="kbd">WITH NOCHECK</span>) check constraints</label>
    <label className="schema-toggle"><input type="checkbox" checked={options.ignoreWithNocheckOnForeignKeys} onChange={event => setOptions(current => ({...current, ignoreWithNocheckOnForeignKeys:event.target.checked}))} /> Ignore untrusted (<span className="kbd">WITH NOCHECK</span>) foreign keys</label>
  </div>
}
