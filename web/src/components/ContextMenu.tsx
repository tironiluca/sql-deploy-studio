import { Fragment, useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent } from 'react'

export type ContextMenuItem = { label:string, onSelect:() => void, separatorBefore?:boolean }
export type ContextMenuState = { x:number, y:number, label:string, items:ContextMenuItem[], anchor:HTMLElement }

// A small action menu for the explorer tree. It opens at the pointer (or beside the element it was
// opened from with the keyboard), moves focus into the menu, and closes on Escape, Tab, a press
// outside it, scrolling that moves its trigger, or a viewport resize. onClose(true) asks the owner to return focus to the trigger.
export default function ContextMenu({ menu, onClose }:{ menu:ContextMenuState, onClose:(restoreFocus?:boolean) => void }) {
  const element = useRef<HTMLDivElement>(null)
  const [place, setPlace] = useState({ left:menu.x, top:menu.y })

  useLayoutEffect(() => {
    const box = element.current!.getBoundingClientRect()
    setPlace({ left:Math.max(4, Math.min(menu.x, window.innerWidth - box.width - 4)), top:Math.max(4, Math.min(menu.y, window.innerHeight - box.height - 4)) })
    element.current!.querySelector<HTMLElement>('[role="menuitem"]')?.focus({ preventScroll:true })
  }, [menu])

  useEffect(() => {
    const dismiss = (event:Event) => { if (!element.current?.contains(event.target as Node)) onClose() }
    const initial = menu.anchor.getBoundingClientRect()
    const width = window.innerWidth, height = window.innerHeight
    // A scroll/resize event can arrive after the click that opened the menu,
    // even though the geometry already settled (notably on narrow screens).
    // Only dismiss when the trigger or viewport actually moves.
    const scroll = (event:Event) => {
      if (element.current?.contains(event.target as Node)) return
      const next = menu.anchor.getBoundingClientRect()
      if (!menu.anchor.isConnected || Math.abs(next.x - initial.x) > 1 || Math.abs(next.y - initial.y) > 1) onClose()
    }
    const resize = () => { if (window.innerWidth !== width || window.innerHeight !== height) onClose() }
    const close = () => onClose()
    document.addEventListener('pointerdown', dismiss, true)
    document.addEventListener('scroll', scroll, true)
    window.addEventListener('resize', resize)
    window.addEventListener('blur', close)
    return () => {
      document.removeEventListener('pointerdown', dismiss, true)
      document.removeEventListener('scroll', scroll, true)
      window.removeEventListener('resize', resize)
      window.removeEventListener('blur', close)
    }
  }, [menu, onClose])

  function handleKey(event:KeyboardEvent<HTMLDivElement>) {
    const items = Array.from(element.current!.querySelectorAll<HTMLElement>('[role="menuitem"]'))
    const index = items.indexOf(document.activeElement as HTMLElement)
    const move = (to:number) => { event.preventDefault(); items[(to + items.length) % items.length]?.focus() }
    switch (event.key) {
      case 'ArrowDown': move(index + 1); break
      case 'ArrowUp': move(index - 1); break
      case 'Home': move(0); break
      case 'End': move(items.length - 1); break
      case 'Escape': case 'Tab': event.preventDefault(); event.stopPropagation(); onClose(true); break
    }
  }

  return <div ref={element} className="query-context-menu" role="menu" aria-label={menu.label} style={place} onKeyDown={handleKey} onContextMenu={event => event.preventDefault()}>
    {menu.items.map(item => <Fragment key={item.label}>
      {item.separatorBefore && <div role="separator" />}
      <button type="button" role="menuitem" tabIndex={-1} onClick={() => { onClose(true); item.onSelect() }}>{item.label}</button>
    </Fragment>)}
  </div>
}
