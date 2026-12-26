# Third-party notices

Waymark includes material from the projects below. Their licenses apply to that material.

## Betterleaks

The provider detection rules in `src/Waymark.Core/Security/Rules/ProviderRules*.g.cs` are generated from the rule catalog of
[Betterleaks](https://github.com/betterleaks/betterleaks) (`config/betterleaks.toml`, release v1.10.1) by
`tools/redaction-rules/generate_provider_rules.py`.

```
MIT License

Copyright (c) 2026 Zachary Rice

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Simple Icons and the logos of connected apps

The logos in `src/Waymark.Host/Ui/ConnectorLogos.g.cs` are taken unchanged from [Simple Icons](https://github.com/simple-icons/simple-icons) 16.41.0
(CC0 1.0) by `tools/connector-logos/generate.mjs`: Angular (CC BY 4.0, [angular.dev/press-kit](https://angular.dev/press-kit)), Astro, Bun, Cloudflare,
Google Chrome, Hugging Face, MDN Web Docs and Svelte.

They are trademarks of their owners. Waymark shows them only to say which app a connector works with; it is not affiliated with these projects or
endorsed by them.

## tree-sitter grammars (Java included)

Python, TypeScript, JavaScript and Java source is parsed with the grammars that the `TreeSitter.DotNet` NuGet package ships as native libraries, the
[tree-sitter-java](https://github.com/tree-sitter/tree-sitter-java) grammar among them. They are used as published, under their MIT licenses, which
travel with that package; Waymark adds no grammar code of its own.

## Gradle and Maven wrapper checksums

No checksum data is bundled. To check a project's wrapper jar before a Java build, Waymark fetches the checksum that Gradle publishes at
`services.gradle.org/distributions/gradle-<version>-wrapper.jar.sha256`, or the `.sha1` of `org.apache.maven.wrapper:maven-wrapper` on Maven Central,
and keeps the answer in its data folder. Gradle and the Maven Wrapper are Apache License 2.0 projects; Waymark does not include or run their code.
