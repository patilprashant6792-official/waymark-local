# Language support: Java

Java is read, looked up and built with the same tools as C#, Python and TypeScript: no Java tool is added, the existing ones learn the language.
This page says what each part does, where it stops, and what keeps it safe.

## What works

- `code_skeleton`, `code_outline`, `code_method`, `code_search`, `code_callers`, `code_types`, `code_grep` and `code_read` on `.java`, and on JSP pages (`.jsp`, `.jspx`, `.jspf`, `.tag`, `.tagx`) through their Java. `code_read` reads a range or the lines with a word of a file over its size limit as a stream.
- `memory_save` and `memory_recall` with steps such as `src/main/java/com/acme/OrderService.java:OrderService.place`.
- `pkg_search`, `pkg_find`, `pkg_outline` and `pkg_expand` with `ecosystem: "maven"`, at the version the build pins; `packageId: "jdk"` for the Java platform itself.
- `file_replace` with `mode: "java"`, which renames identifiers and never touches strings, text blocks or comments.
- `cmd_project` actions `java_info`, `java_deps`, `java_resolve`, `java_build`, `java_clean`, `java_test`, `java_lint`, `java_format`, `java_task` and `java_run`, and `cmd_proc` for Java servers and the Gradle and Kotlin daemons.

## What is indexed

The tree-sitter Java grammar parses each file; nothing is compiled.

| Java | Index entry |
|---|---|
| `package a.b;` | the namespace of every type; full names are `a.b.Outer.Inner` |
| `import`, `import static`, `import module` | usings, as written; static imports also give receivers |
| `class`, `interface`, `enum`, `record`, `@interface` | types; nested types are their own entries |
| methods, constructors, fields (one per declarator), enum constants, annotation elements | members, with one-line signatures and `throws` |
| annotations | attributes, one per line, so `code_search(memberType='Attribute')` finds `RestController`, `Transactional`, `Test` |
| Javadoc and `///` comments | the first sentence |
| `module-info.java` | one entry named after the module |
| compact source files (methods outside a class) | functions and variables, like a Python module |

Calls are stored with the receiver's declared type where the file tells it: fields, parameters, typed locals, `var x = new Foo()`, `this`, `super`, static imports, method references and `new`, and the element of a JDK container declared with type arguments (`accounts.get(id)` on a `Map<String, Account>` is an `Account`; also lists, queues, sets, `Optional`, iterators and futures). In a JSP page, a local of one scriptlet is known in the blocks after it. A capitalised name no declaration explains is taken as a type and marked guessed.

Files are read as UTF-8 (with or without a byte order mark) or UTF-16 with a mark; a file that is not valid UTF-8 is read as ISO-8859-1, so `café()` keeps its last letter. Unicode escapes in names are decoded as javac does (`\u0061scii` is `ascii`). A field written `int b[]` is `int[] b`. `code_outline` heads a nested type by its name in the package (`Order.Builder`) and keeps a type's parameters on its header (`Members<K extends Comparable<? super K>, V>`). An unclosed `<%` in a JSP page runs to the end of the page, so its code is kept.

The index keeps one entry per file and skips a file it has already read. When a Waymark upgrade changes what is read from a file, every file is read once again after the install (the stored entry carries the version of the extraction), so give a large workspace a minute before searching.

Files are classified, the first rule winning: tests (`src/test`, `*Test`, `@Test` ...), tools (`@Tool`, `@McpTool`), entry points (`@SpringBootApplication`, `@QuarkusMain`, `main`), dependency injection (`@Configuration`, `@Bean`, Guice modules ...), controllers (`@RestController`, `@Path`, servlets, gRPC services), entities (`@Entity`, `@Document` ...), configuration (`module-info.java`, `@ConfigurationProperties`), interfaces, source. JSP pages are views.

### Generated members

Members that exist only after compilation are added with the modifier `generated`, the annotation that made them, and the lines of their field or annotation. An explicit member of the same name always wins. Lombok rules apply only when the file imports from `lombok`.

| Source | Added |
|---|---|
| `@Getter`, `@Setter`, `@Data`, `@Value` | accessors (`isX` for `boolean`), and for `@Data` and `@Value` their constructors, `equals`, `hashCode`, `toString` |
| `@NoArgsConstructor`, `@AllArgsConstructor`, `@RequiredArgsConstructor` | the constructor, so constructor injection shows |
| `@Builder`, `@SuperBuilder`, `@With` | `builder()`, the builder type, `withX` |
| `@Slf4j`, `@Log4j2`, `@Log` and the like | the `log` field, so `log.info(...)` has a receiver |
| `@Accessors` | accessor names follow `fluent`, `chain` and `prefix` |
| records | accessors and the canonical constructor |
| enums | `values()` and `valueOf(String)` |

Not added: `@Delegate`, `@UtilityClass`, `lombok.config` naming, MapStruct implementations, and anything an annotation processor writes. That generated code is in `target/generated-sources` or `build/generated`, which stay readable and are indexed with the classification `generated`, ranked last.

## Projects

`code_skeleton` reads each project from its files; no build tool runs and nothing is downloaded for a skeleton.

| Project | Recognised by |
|---|---|
| Maven, single or multi-module | `pom.xml`, `<modules>` (Maven 4 also `<subprojects>`), `.mvn/` |
| Gradle, Groovy or Kotlin DSL | `settings.gradle(.kts)`, `build.gradle(.kts)`, `include`, `includeBuild`, `buildSrc`, `build-logic` |
| Android | the `com.android.application` or `com.android.library` plugin |
| Spring Boot, Quarkus, Micronaut | parent, platform BOM or plugin |
| Ant, sources without a build | `build.xml`, `.classpath`, `*.iml`: indexed, no typed commands |

A folder with both a `pom.xml` and a Gradle build is Gradle when `settings.gradle*` or `gradlew` is there; the `tool` option overrides it. A build's output folders are blocked by where they are: `target` beside a `pom.xml`, `build` beside a Gradle build, `out` beside an `.idea` folder or an `.iml` file; the refusal names that marker. Folders with nothing a tool may open (output folders, key folders) are left out of the skeleton tree.

## Versions and where they come from

Each dependency line of the skeleton ends with its source, and the first exact answer wins:

1. `(java_deps)`: a kept `java_deps` result, while no build file changed since.
2. `(lock)`: `gradle.lockfile` and the older lock files.
3. `(pom)`, `(property)`, `(parent name version, property p)`, `(BOM name version)`: the POM with its properties, its parent chain and every imported BOM, read statically as Maven would (depth 10, at most 200 POMs, active-by-default profiles only). Parent versions such as `${revision}` are filled in, and the Java release follows `${java.version}` through the chain (`spring-boot-starter-parent` sets it that way).
4. `(catalog)`, `(literal)`, `(property name)`: Gradle version catalogs, string and map coordinates (also `version: someVariable`), versions taken from `ext`, `def`, `val` or `gradle.properties`, `libs.x.y`, `platform(...)` and the Spring Boot plugin's BOM. Build scripts are read as text, never evaluated. A subproject without a toolchain of its own takes the root build's.
5. `(unresolved: ...)`: ranges, `LATEST`, `+`, computed versions, a variable set only in code, and transitive dependencies no BOM manages. When a platform's BOM is not on this computer yet, the reason says so. `pkg_*` then asks for `version` or one `java_deps` run.

A missing parent or BOM POM is fetched on the first `pkg_*` call for the project and cached, so the next skeleton shows the version; the list of missing POMs is shown only where a version is unresolved. A sibling module is shown as a module of the workspace, not as a package. A Gradle project with no subprojects is headed by its build file, one with subprojects by its settings file.

## Packages (`ecosystem: "maven"`)

- `packageId` is `group:artifact`; with a workspace a bare artifact is enough when one dependency has that name.
- The sources jar is read by syntax. An artifact without one is read from its class files, as data: no docs, and parameter names only when the jar kept them. Kotlin libraries are shown as their JVM API.
- Public and protected types only; shaded copies are left out; `internal` and `impl` packages, and packages `module-info` does not export, are marked internal and ranked last.
- A BOM or parent POM has no API: the lookup lists what it manages. A relocation and a Gradle module redirect are followed once.
- `~/.m2/repository` and the Gradle cache are read before the network; a `-SNAPSHOT` only from them. Only the configured public repositories are read (`Waymark:Maven:RepositoryUrls`, Maven Central then Google Maven by default): private ones need credentials from `settings.xml`, which Waymark never opens.
- `packageId: "jdk"` reads the `java.*` modules of an installed JDK's `lib/src.zip`: the major given as `version`, else the project's Java release, else the highest JDK installed.

## Commands

Each `java_*` action detects Maven or Gradle, builds the argument list itself, and starts the tool as `java` plus its launcher class: `GradleWrapperMain` with the wrapper jar, `MavenWrapperMain`, or the classworlds launcher of a Maven or Gradle home. No `mvnw`, `gradlew`, `.cmd` or `.bat` script is run. Maven always gets `-B -ntp`, Gradle `--no-daemon --console=plain`.

Which tool runs: a Gradle wrapper or a Maven wrapper with its jar runs its own version; a script-only Maven wrapper runs the distribution it already unpacked in `~/.m2/wrapper/dists`, else the installed Maven. `java_info` shows it on its `tool` line, and the approval card names it ("Runs with JDK 21 ... and the installed Maven 3.10.2"); an unused wrapper adds no download line.

The JDK is the lowest installed one that satisfies the project's Java release and the requirement of the tool that runs (its version read from the wrapper or from the installed tool's own jars: Gradle 9 needs 17). When the build sets no release, the framework's floor applies too: Spring Boot 3 and later, Quarkus 3 and Micronaut 4 need 17. `jdk` picks another, and `JAVA_HOME` of the child is set to it. Test totals come from the JUnit XML reports; compiler, Checkstyle, Spotless, test and plugin failures are parsed into findings with workspace paths, also when a plugin prints them relative to its module. The gates are in [commands-policy.md](../commands-policy.md#java-cmd_project-actions-java_).

| Action | Notes |
|---|---|
| `java_build` | `goal`: `compile` (default), `testCompile`, `package` (tests skipped), and for Maven `install` (tests skipped), which puts the modules into `~/.m2` |
| `java_run` | Spring Boot, Quarkus, Micronaut, the application plugin, `exec:java` with `mainClass`, or `kind: jar` with `jar` (a jar from the project's own `target/` or `build/` is accepted although those folders are hidden from reading) |
| `java_run` with a Maven `module` | runs that module only, without `-am` (which would run the goal in every module it uses), so its sibling modules come from `~/.m2`: run `java_build` with goal `install` first after changing them |
| `java_run` with a module of a `${revision}` reactor | refused when no flatten-maven-plugin rewrites the version, because the installed POMs keep `${revision}`; the message names the two calls that work: `java_build` goal `package` for the module, then `java_run` `kind: jar` with its jar |

## Security

- Blocked for every tool: `settings.xml`, `settings-security.xml`, `local.properties`, `keystore.properties`, `signing.properties`, key stores and signing keys, and the folders `.gradle`, `.m2`, `.kotlin`.
- Spring settings files (`application*.properties`, `application*.yml`, `bootstrap*`) are blocked like `appsettings*.json`; `code_read` shows their keys only, every value replaced by a placeholder.
- The sensitive-word path rule (`secret`, `token`, `password` ...) does not apply to `.java` files by default, because Java paths are package names (`auth/token/JwtTokenProvider.java`). Such files are indexed, searched and listed like any other; other files in those folders stay blocked. `Waymark:Files:KeywordExemptExtensions` changes the list; blocked names, folders, your rules and content redaction still apply.
- Redaction leaves alone what only shows a setting's shape: `${VAR}`, `$(command)`, printf templates (`password=%s`), the last part of a qualified class name and Gradle build-service names (`Name_<uuid>`). A real value is hidden up to a backtick or a table-cell border, never the rest of the line.
- Every Java build action asks: see [safety.md](../safety.md).

## Limits

- No type checking: overloads are told apart by parameter count and written types, not by inference. A call on the result of another call has no receiver type, except an element of a JDK container declared with type arguments (`accounts.get(id).close()`).
- Kotlin, Scala and Groovy sources are not indexed (they stay readable). Expression Language and JSTL tags in JSP pages are not calls; `code_grep` finds them.
- Classifier artifacts (`jdk8`, `linux-x86_64`) cannot be chosen in `pkg_*`.
- The launch arguments of Gradle 9 and Maven 4 follow their published launchers; a future change there may need an update.
