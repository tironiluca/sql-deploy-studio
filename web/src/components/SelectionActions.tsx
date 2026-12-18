type Props = {
  total: number
  filtered: number
  selected: number
  isFiltered: boolean
  disabled?: boolean
  onSelectAll: () => void
  onSelectFiltered: () => void
  onClear: () => void
}

// Bulk-selection controls for a filterable checkbox list: "Select all" ticks
// every item, "Select filtered" ticks only the rows the current filter shows
// (added to whatever is already ticked, so several filters can be combined).
export default function SelectionActions({ total, filtered, selected, isFiltered, disabled, onSelectAll, onSelectFiltered, onClear }: Props){
  return (
    <div className="selection-actions">
      <button type="button" className="link-button" disabled={disabled || !total} onClick={onSelectAll}>Select all ({total})</button>
      {isFiltered && <button type="button" className="link-button" disabled={disabled || !filtered} onClick={onSelectFiltered}>Select filtered ({filtered})</button>}
      <button type="button" className="link-button" disabled={disabled || !selected} onClick={onClear}>Clear</button>
      <span className="hint selection-count">{selected} of {total} selected</span>
    </div>
  )
}
