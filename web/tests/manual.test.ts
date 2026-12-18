import { test } from 'node:test'
import assert from 'node:assert/strict'
import { manual, startTopic } from '../src/manual'
import { navigationGroups } from '../src/components/AppNavigation'

const pages = navigationGroups.flatMap(group => group.items.map(item => item.id))

test('every section in the navigation has a manual topic', () => {
  assert.deepEqual(Object.keys(manual).sort(), [...pages].sort())
})

test('every topic explains what the section is for and how to use it', () => {
  for (const [id, topic] of [['start', startTopic] as const, ...Object.entries(manual)]) {
    assert.ok(topic.summary.trim().length > 20, `${id} needs a summary`)
    assert.ok(topic.steps.length >= 2, `${id} needs steps`)
    assert.equal(new Set(topic.steps).size, topic.steps.length, `${id} repeats a step`)
    assert.equal(new Set(topic.notes ?? []).size, (topic.notes ?? []).length, `${id} repeats a note`)
  }
})
