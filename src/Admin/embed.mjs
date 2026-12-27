// Store a single compressed copy. The server decodes it for clients without br.
import { brotliCompressSync, constants } from 'node:zlib'
import { readFileSync, writeFileSync, readdirSync, mkdirSync } from 'node:fs'
import { basename } from 'node:path'

mkdirSync('dist/embed')
let total = 0
const files = ['index.html', ...readdirSync('dist/assets').map(f => 'assets/' + f)]
for (const file of files) {
  if (file !== 'index.html' && !/^assets\/[\w.-]+\.(js|css|svg)$/.test(file))
    throw Error('Unsupported admin asset ' + file)
  const bytes = brotliCompressSync(readFileSync('dist/' + file), {
    params: { [constants.BROTLI_PARAM_QUALITY]: 11 },
  })
  writeFileSync('dist/embed/' + basename(file) + '.br', bytes)
  total += bytes.length
}
console.log('Embedded admin assets', files.length, 'files,', total, 'bytes (br)')
