// The site uses a small, fixed subset of HTML. Resolve anchors against the page
// the reader is on, including when a link is just a fragment such as #install.
export function inlineText(html, url) {
  return html.replace(/<a\b[^>]*\bhref="([^"]+)"[^>]*>([\s\S]*?)<\/a>/g,
    (_, href, label) => `[${label}](${new URL(href.replaceAll('&amp;', '&'), url).href})`)
    .replace(/<code>([\s\S]*?)<\/code>/g, '`$1`').replace(/<\/?(?:b|strong)>/g, '**')
    .replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').replaceAll('&amp;', '&').replaceAll('&lt;', '<').replaceAll('&gt;', '>').trim();
}

export function guideText(html, url) {
  const blocks = [];
  for (const [, tag, body] of html.matchAll(/<(h2|h3|p|pre|ul|ol)\b[^>]*>([\s\S]*?)<\/\1>/g)) {
    if (tag === 'pre') {
      const code = body.replace(/<\/?code>/g, '').replaceAll('&lt;', '<').replaceAll('&gt;', '>').replaceAll('&amp;', '&');
      blocks.push(`\`\`\`\n${code}\n\`\`\``);
    } else if (tag === 'ul' || tag === 'ol') {
      const items = [...body.matchAll(/<li\b[^>]*>([\s\S]*?)<\/li>/g)];
      blocks.push(items.map(([, item], i) => `${tag === 'ol' ? i + 1 + '.' : '-'} ${inlineText(item, url)}`).join('\n'));
    } else {
      const prefix = tag === 'h2' ? '### ' : tag === 'h3' ? '#### ' : '';
      blocks.push(prefix + inlineText(body, url));
    }
  }
  return blocks.join('\n\n');
}
