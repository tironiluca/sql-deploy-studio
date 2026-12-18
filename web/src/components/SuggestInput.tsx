import { useEffect, useId, useRef, useState, type KeyboardEvent } from 'react'
import { activeToken, filterSuggestions, pickSuggestion, splitList, type Suggestion } from '../sql/suggest'
import '../styles/suggest.css'

type Props = {
  label:string, value:string, onChange:(value:string) => void, suggestions:Suggestion[],
  /** Treat the value as a comma separated list and complete the word after the last comma. */
  multi?:boolean, maxLength?:number, onPick?:(item:Suggestion) => void,
}

// A text field that stays free-form, so names can still be typed when metadata is unavailable.
export default function SuggestInput({ label, value, onChange, suggestions, multi = false, maxLength, onPick }:Props) {
  const id = useId()
  const list = useRef<HTMLUListElement>(null)
  const [open, setOpen] = useState(false)
  const [active, setActive] = useState(-1)
  // A single value that was not edited yet lists every option, like a select, instead of only itself.
  const [edited, setEdited] = useState(false)
  const { head, token } = activeToken(value, multi)
  const items = filterSuggestions(suggestions, multi || edited ? token : '', multi ? splitList(head) : [])
  const visible = open && items.length > 0
  const index = active < items.length ? active : -1

  useEffect(() => { if (visible && index >= 0) list.current?.children[index]?.scrollIntoView({ block:'nearest' }) }, [visible, index])

  function choose(item:Suggestion) {
    onChange(pickSuggestion(value, item.value, multi))
    onPick?.(item)
    setActive(-1); setEdited(false)
    // A list keeps offering the remaining names so several can be picked in a row.
    setOpen(multi)
  }
  function keyDown(event:KeyboardEvent<HTMLInputElement>) {
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault()
      if (!visible) { setOpen(true); return }
      const step = event.key === 'ArrowDown' ? 1 : -1
      setActive(index < 0 ? (step > 0 ? 0 : items.length - 1) : (index + step + items.length) % items.length)
    } else if (event.key === 'Enter' && visible && index >= 0) {
      event.preventDefault(); choose(items[index])
    } else if (event.key === 'Escape' && visible) {
      event.preventDefault(); setOpen(false)
    }
  }

  return <div className="suggest-field">
    <label>{label}<input className="input" role="combobox" aria-autocomplete="list" aria-expanded={visible} aria-controls={visible ? `${id}-list` : undefined}
      aria-activedescendant={visible && index >= 0 ? `${id}-${index}` : undefined} autoComplete="off" spellCheck={false} maxLength={maxLength} value={value}
      onChange={event => { onChange(event.target.value); setEdited(true); setOpen(true); setActive(-1) }}
      onFocus={() => { setOpen(true); setEdited(false) }} onClick={() => setOpen(true)} onBlur={() => { setOpen(false); setActive(-1) }} onKeyDown={keyDown} /></label>
    {visible && <ul id={`${id}-list`} ref={list} className="suggest-list" role="listbox" aria-label={`${label} suggestions`} onMouseDown={event => event.preventDefault()}>
      {items.map((item, position) => <li key={item.value} id={`${id}-${position}`} role="option" className="suggest-option" aria-selected={position === index} onClick={() => choose(item)}>
        <span>{item.value}</span>{item.detail && <small>{item.detail}</small>}
      </li>)}
    </ul>}
  </div>
}
