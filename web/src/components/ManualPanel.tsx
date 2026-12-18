import { useEffect, useRef, useState } from 'react'
import { navigationGroups, type AppPage } from './AppNavigation'
import { manual, startTopic, type ManualTopicId } from '../manual'

interface Props {
  open: boolean
  page: AppPage
  onClose: () => void
  onNavigate: (page: AppPage) => void
}

const pages = navigationGroups.flatMap(group => group.items)

export default function ManualPanel({ open, page, onClose, onNavigate }: Props) {
  const dialog = useRef<HTMLDialogElement>(null)
  const body = useRef<HTMLDivElement>(null)
  const [topicId, setTopicId] = useState<ManualTopicId>(page)

  // Open on the section the person is looking at; they can then browse any other section.
  useEffect(() => {
    const element = dialog.current
    if (!element) return
    if (!open) { if (element.open) element.close(); return }
    setTopicId(page)
    if (!element.open) element.showModal()
  }, [open, page])

  useEffect(() => { body.current?.scrollTo({ top: 0 }) }, [topicId, open])

  const title = topicId === 'start' ? 'Getting started' : pages.find(item => item.id === topicId)!.label
  const topic = topicId === 'start' ? startTopic : manual[topicId]

  function goToSection() {
    if (topicId === 'start') return
    onNavigate(topicId)
    onClose()
    window.setTimeout(() => document.getElementById('main-content')?.focus(), 0)
  }

  return <dialog ref={dialog} className="manual-panel" aria-labelledby="manual-title" onCancel={onClose} onClose={onClose}
    onClick={event => { if (event.target === event.currentTarget) onClose() }}>
    <div className="manual-content">
      <header className="manual-header">
        <h2 id="manual-title">Manual</h2>
        <button type="button" className="navigation-icon-button" aria-label="Close manual" onClick={onClose}>
          <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="m6 6 12 12M6 18 18 6" /></svg>
        </button>
      </header>
      <div className="manual-body" ref={body}>
        <label className="manual-picker" htmlFor="manual-topic">Section</label>
        <select id="manual-topic" className="select" value={topicId} onChange={event => setTopicId(event.target.value as ManualTopicId)}>
          <option value="start">Getting started</option>
          {navigationGroups.map(group => <optgroup key={group.label} label={group.label}>
            {group.items.map(item => <option key={item.id} value={item.id}>{item.label}{item.id === page ? ' (this page)' : ''}</option>)}
          </optgroup>)}
        </select>
        <article className="manual-topic" aria-labelledby="manual-topic-title">
          <h3 id="manual-topic-title">{title}</h3>
          <p className="manual-summary">{topic.summary}</p>
          <h4>How to use it</h4>
          <ol>{topic.steps.map(step => <li key={step}>{step}</li>)}</ol>
          {!!topic.notes?.length && <>
            <h4>Good to know</h4>
            <ul>{topic.notes.map(note => <li key={note}>{note}</li>)}</ul>
          </>}
          {topicId !== 'start' && topicId !== page && <button type="button" className="btn" onClick={goToSection}>Go to {title}</button>}
        </article>
      </div>
    </div>
  </dialog>
}
