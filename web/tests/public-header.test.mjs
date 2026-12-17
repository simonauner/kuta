import assert from 'node:assert/strict'
import { test } from 'node:test'
import { transformWithOxc } from 'vite'
import { readFile, writeFile, mkdtemp, rm } from 'node:fs/promises'
import { pathToFileURL } from 'node:url'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import sv from '../src/locales/sv.json' with { type: 'json' }
import en from '../src/locales/en.json' with { type: 'json' }

test('public header marks the current page and links the flag to the same page in the other language', async () => {
  const directory = await mkdtemp(new URL('../node_modules/public-header-test-', import.meta.url))
  const source = new URL('../src/components/public-header.tsx', import.meta.url)
  const { code } = await transformWithOxc(await readFile(source, 'utf8'), source.pathname, {
    jsx: { runtime: 'automatic' },
  })
  const compiled = `${directory}/public-header.mjs`
  await writeFile(compiled, code)
  try {
    const { PublicHeader } = await import(pathToFileURL(compiled).href)
    const render = (language, page) =>
      renderToStaticMarkup(
        createElement(PublicHeader, {
          labels: (language === 'en' ? en : sv).publicHeader,
          language,
          page,
        }),
      )
    const home = render('sv', 'index')
    assert.match(home, /href="\/" aria-current="page">Startsida/)
    assert.match(home, /class="language-link" href="\/en"/)
    const features = render('en', 'features')
    assert.match(features, /href="\/en\/features" aria-current="page">Features/)
    assert.match(features, /href="\/en\/strava">From Strava/)
    assert.match(features, /class="language-link" href="\/features"/)
    assert.match(render('en', 'index'), /class="language-link" href="\/"/)
    const privacy = render('sv', 'privacy')
    assert.match(privacy, /class="language-link" href="#english"/)
    assert.doesNotMatch(privacy, /aria-current/)
  } finally {
    await rm(directory, { recursive: true, force: true })
  }
})
