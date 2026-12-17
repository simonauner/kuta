type PublicHeaderProps = {
  labels: {
    home: string
    homeLabel: string
    features: string
    fromStrava: string
    navigation: string
    otherLanguage: string
    logIn: string
  }
  language: 'sv' | 'en'
  // File name without .html, e.g. index, features, privacy
  page: string
}

// Vite renders this into every public HTML page, so they share one header.
export function PublicHeader({ labels, language, page }: PublicHeaderProps) {
  const prefix = language === 'en' ? '/en' : ''
  const pagePath = page === 'index' ? '' : `/${page}`
  // Privacy and terms are one bilingual page each, with the English text under #english.
  const otherHref = ['privacy', 'terms'].includes(page)
    ? '#english'
    : (language === 'en' ? '' : '/en') + pagePath || '/'
  const otherLanguage = language === 'en' ? 'sv' : 'en'
  const links = [
    ['', labels.home],
    ['/features', labels.features],
    ['/strava', labels.fromStrava],
  ]
  return (
    <header className="site-header wrap">
      <a className="wordmark" href={prefix || '/'} aria-label={labels.homeLabel}>
        <picture>
          <source media="(prefers-color-scheme: dark)" srcSet="/brand/logo-light.svg" />
          <img src="/brand/logo.svg" alt="" width="152" height="51" />
        </picture>
      </a>
      <nav aria-label={labels.navigation}>
        {links.map(([path, label]) => (
          <a
            key={path}
            href={prefix + path || '/'}
            aria-current={path === pagePath ? 'page' : undefined}
          >
            {label}
          </a>
        ))}
        <a className="language-link" href={otherHref} lang={otherLanguage} hrefLang={otherLanguage}>
          <img
            src={`/flags/${otherLanguage === 'en' ? 'gb' : 'se'}.svg`}
            alt={labels.otherLanguage}
            width={otherLanguage === 'en' ? 32 : 26}
            height="16"
          />
        </a>
        <a className="login-link" href="/app">
          {labels.logIn}
        </a>
      </nav>
    </header>
  )
}
