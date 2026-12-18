import { THEME_GROUPS, THEME_TOKENS, useTheme } from './preferences'
import { THEME_PALETTES } from './palettes'

function toHexColor(value: string): string {
  if (!value) return '#000000'
  if (value.startsWith('#')) return value.length === 7 ? value : '#000000'
  const match = value.match(/rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)/)
  if (!match) return '#000000'
  const [, r, g, b] = match
  return '#' + [r, g, b].map(n => Number(n).toString(16).padStart(2, '0')).join('')
}

export default function AppearanceSettings() {
  const { palette, setPalette, overrides, getValue, setValue, resetValue, resetAll, ready, error } = useTheme()
  const hasOverrides = Object.keys(overrides).length > 0

  return (
    <>
      {error && <p role="alert">{error}</p>}
      {!ready && <p role="status">Loading account appearance…</p>}
      <div className="button-row" style={{ justifyContent: 'space-between' }}>
        <p className="hint" style={{ margin: 0 }}>Choose a palette, then customize its colors. Changes apply immediately and are saved to your account.</p>
        <button type="button" className="btn nav-button" onClick={resetAll} disabled={!ready || !!error || !hasOverrides}>Reset palette colors</button>
      </div>

      <fieldset className="theme-palettes" disabled={!ready || !!error} aria-describedby="theme-palette-hint">
        <legend>Default palettes</legend>
        <p id="theme-palette-hint" className="hint">Choosing a palette resets custom colors to that palette's defaults.</p>
        <div className="theme-palette-grid">
          {THEME_PALETTES.map(option => (
            <label key={option.id} className={`theme-palette${palette === option.id ? ' selected' : ''}`}>
              <span className="theme-palette-preview" aria-hidden="true" style={{ background: option.colors['--bg'] }}>
                {['--panel', '--panel-raised', '--accent', '--ok'].map(key => (
                  <span key={key} style={{ background: option.colors[key as keyof typeof option.colors] }} />
                ))}
              </span>
              <span className="theme-palette-title"><input type="radio" name="app-palette" value={option.id}
                checked={palette === option.id} onChange={() => setPalette(option.id)} aria-label={option.label} />{option.label}</span>
              <span className="hint">{option.description}</span>
            </label>
          ))}
        </div>
      </fieldset>

      {THEME_GROUPS.map(group => (
        <div key={group} className="theme-group">
          <h4>{group}</h4>
          <div className="theme-token-grid">
            {THEME_TOKENS.filter(t => t.group === group).map(token => {
              const value = getValue(token.key)
              const overridden = token.key in overrides
              return token.type === 'color' ? (
                <div key={token.key} className="theme-token-row">
                  <input
                    disabled={!ready || !!error}
                    type="color"
                    className="theme-color-input"
                    value={toHexColor(value)}
                    onChange={e => setValue(token.key, e.target.value)}
                    title={token.label}
                  />
                  <span className="theme-token-label">{token.label}</span>
                  {overridden && (
                    <button type="button" className="link-button theme-reset-token" onClick={() => resetValue(token.key)}>reset</button>
                  )}
                </div>
              ) : (
                <div key={token.key} className="theme-token-row theme-token-row-text">
                  <div className="theme-token-row-text-header">
                    <span className="theme-token-label">{token.label}</span>
                    {overridden && (
                      <button type="button" className="link-button theme-reset-token" onClick={() => resetValue(token.key)}>reset</button>
                    )}
                  </div>
                  <input
                    disabled={!ready || !!error}
                    className="input theme-text-input"
                    value={value}
                    onChange={e => setValue(token.key, e.target.value)}
                    title={token.label}
                  />
                </div>
              )
            })}
          </div>
        </div>
      ))}
    </>
  )
}
