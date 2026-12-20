# Changelog

## [0.94.0](https://github.com/SlimPlanet/SlimFaas/compare/0.93.2...0.94.0) (2026-12-19)


### Features

* **scaling:** use observed pod capacity for waiting HTTP requests ([#636](https://github.com/SlimPlanet/SlimFaas/issues/636)) ([a4b5812](https://github.com/SlimPlanet/SlimFaas/commit/a4b5812774cc80dae39dadac93dcb2234f9dc0cc))


### Bug Fixes

* **demo:** wake stream replicas without a direct HTTP invocation ([#638](https://github.com/SlimPlanet/SlimFaas/issues/638)) ([951d650](https://github.com/SlimPlanet/SlimFaas/commit/951d650750f3871ef5c08d909e1683aa624c5bd3)), closes [#637](https://github.com/SlimPlanet/SlimFaas/issues/637)

## [0.93.2](https://github.com/SlimPlanet/SlimFaas/compare/0.93.1...0.93.2) (2026-12-18)


### Bug Fixes

* **local:** detect IPv6-only and IPv4-only listeners on node ports ([#630](https://github.com/SlimPlanet/SlimFaas/issues/630)) ([989a264](https://github.com/SlimPlanet/SlimFaas/commit/989a2641baea12198f85a8099d7ba147287be8f1))
* **traffic:** show the replica selected by HTTP admission ([#629](https://github.com/SlimPlanet/SlimFaas/issues/629)) ([0538291](https://github.com/SlimPlanet/SlimFaas/commit/0538291863b7bc89102cf9fb8d40f1aa52ccdb0a))

## [0.93.1](https://github.com/SlimPlanet/SlimFaas/compare/0.93.0...0.93.1) (2026-12-18)


### Bug Fixes

* **local:** stop macOS nodes on Ctrl+C and detect occupied node ports ([#624](https://github.com/SlimPlanet/SlimFaas/issues/624)) ([d9bf7be](https://github.com/SlimPlanet/SlimFaas/commit/d9bf7bef0692ae10dae31f10e59b1824ba2f91ca)), closes [#623](https://github.com/SlimPlanet/SlimFaas/issues/623)
* **scaling:** prevent scale-down stabilization from adding replicas ([#622](https://github.com/SlimPlanet/SlimFaas/issues/622)) ([c7c5a4e](https://github.com/SlimPlanet/SlimFaas/commit/c7c5a4e0a956151c83a42b0b70226954da482630)), closes [#621](https://github.com/SlimPlanet/SlimFaas/issues/621)
* **streams:** scale from total work and rotate equally loaded replicas ([#626](https://github.com/SlimPlanet/SlimFaas/issues/626)) ([936cce3](https://github.com/SlimPlanet/SlimFaas/commit/936cce3e3635d6ffa8258b0e60a1569b87bb8c5a)), closes [#625](https://github.com/SlimPlanet/SlimFaas/issues/625)

## [0.93.0](https://github.com/SlimPlanet/SlimFaas/compare/0.92.1...0.93.0) (2026-12-18)


### Features

* add per-pod admission control and adaptive metric scraping ([#614](https://github.com/SlimPlanet/SlimFaas/issues/614)) ([686b0a0](https://github.com/SlimPlanet/SlimFaas/commit/686b0a07b97739ff4f0a465529168c386d7fe05f))
* **slimfaas:** Reconcile function activity safely after elections and measure grouped reads ([#616](https://github.com/SlimPlanet/SlimFaas/issues/616)) ([3bd6c86](https://github.com/SlimPlanet/SlimFaas/commit/3bd6c86d4a0cf452c07775028e78df460751462f))


### Bug Fixes

* **release:** wait for npm dist-tag propagation before promoting channels ([#619](https://github.com/SlimPlanet/SlimFaas/issues/619)) ([62def8f](https://github.com/SlimPlanet/SlimFaas/commit/62def8f9a211469951a4747dd9f114879fe047e5)), closes [#618](https://github.com/SlimPlanet/SlimFaas/issues/618)

## [0.92.1](https://github.com/SlimPlanet/SlimFaas/compare/0.92.0...0.92.1) (2026-12-18)


### Bug Fixes

* **release:** publish SHA256SUMS.sig for CLOMonitor ([#613](https://github.com/SlimPlanet/SlimFaas/issues/613)) ([92421fd](https://github.com/SlimPlanet/SlimFaas/commit/92421fde9daf07b0a9b086141363f67cba2b5403)), closes [#612](https://github.com/SlimPlanet/SlimFaas/issues/612)

## [0.92.0](https://github.com/SlimPlanet/SlimFaas/compare/0.91.0...0.92.0) (2026-12-15)


### Features

* **dashboard:** improve topology layout, message routing and zoom-adaptive labels ([#608](https://github.com/SlimPlanet/SlimFaas/issues/608)) ([01687b5](https://github.com/SlimPlanet/SlimFaas/commit/01687b5d19dfa5009dcd8b3464ae0b168c63e71b))

## [0.91.0](https://github.com/SlimPlanet/SlimFaas/compare/0.90.0...0.91.0) (2026-12-14)


### Features

* **proxy:** support end-to-end HTTP/2 for application traffic ([#598](https://github.com/SlimPlanet/SlimFaas/issues/598)) ([b669e39](https://github.com/SlimPlanet/SlimFaas/commit/b669e399ea9a99a50e8a3097545d3a3ca71bbf56))
* **streams:** add durable broadcast delivery and idempotent publication ([#599](https://github.com/SlimPlanet/SlimFaas/issues/599)) ([e8a1320](https://github.com/SlimPlanet/SlimFaas/commit/e8a1320a281ba66fd834413fd11afe38b8cfdefe))


### Bug Fixes

* **ci:** remove the Dependabot release age gate and guard PR titles ([#603](https://github.com/SlimPlanet/SlimFaas/issues/603)) ([078d529](https://github.com/SlimPlanet/SlimFaas/commit/078d529b3d0e262c766f7c8897466290f3a2641d)), closes [#602](https://github.com/SlimPlanet/SlimFaas/issues/602)
* **release:** forward Docker Hub credentials to stable publishing ([#588](https://github.com/SlimPlanet/SlimFaas/issues/588)) ([280f296](https://github.com/SlimPlanet/SlimFaas/commit/280f296c3c3451ac09e32f85285b73cd7fc43e17))
* **release:** wait for registry indexing and verify npm 12 dist-tags ([#601](https://github.com/SlimPlanet/SlimFaas/issues/601)) ([787b8d0](https://github.com/SlimPlanet/SlimFaas/commit/787b8d0a1869a84e2d509c20ed15fc324dede152))

## [0.90.0](https://github.com/SlimPlanet/SlimFaas/compare/0.89.2...0.90.0) (2026-12-10)


### Features

* isolate public and private function listeners on Kubernetes ([#584](https://github.com/SlimPlanet/SlimFaas/issues/584)) ([dfcd461](https://github.com/SlimPlanet/SlimFaas/commit/dfcd4611abb3543d2361df9212bc73f5728ad564))
* Publish Markdown documentation for CLOMonitor agent readiness ([#570](https://github.com/SlimPlanet/SlimFaas/issues/570)) ([c886ce4](https://github.com/SlimPlanet/SlimFaas/commit/c886ce48a2a4f4168c3bf57e96bed6084f2686bd))


### Bug Fixes

* **ci:** coordinate verifiable releases through reviewed release PRs ([#368](https://github.com/SlimPlanet/SlimFaas/issues/368)) ([9acf000](https://github.com/SlimPlanet/SlimFaas/commit/9acf00097accc10c00fb9e14e18b096f2aaf23b5))
* **ci:** deploy the website with stable releases ([#586](https://github.com/SlimPlanet/SlimFaas/issues/586)) ([a1ebc9a](https://github.com/SlimPlanet/SlimFaas/commit/a1ebc9a489fa4e55830147e3378013721c779432))
* **ci:** handle Raft elections during the Sonar local smoke test ([#582](https://github.com/SlimPlanet/SlimFaas/issues/582)) ([97d8b60](https://github.com/SlimPlanet/SlimFaas/commit/97d8b601fb62a48303c2474710aad55564b57a23))
* **ci:** stabilize Windows readiness and HTTP connection tests ([#571](https://github.com/SlimPlanet/SlimFaas/issues/571)) ([e1605ff](https://github.com/SlimPlanet/SlimFaas/commit/e1605ff43ec9382ef273c881c2e0cd81f62bbcb0))
* Group Dependabot security updates and enforce a 7-day release age ([#576](https://github.com/SlimPlanet/SlimFaas/issues/576)) ([c4fee1e](https://github.com/SlimPlanet/SlimFaas/commit/c4fee1eb5e3c78533dcd4a4aaa1a0fddb5e0ba9e))
* harden Sonar findings and make MCP upstream TLS verification configurable ([#565](https://github.com/SlimPlanet/SlimFaas/issues/565)) ([6575800](https://github.com/SlimPlanet/SlimFaas/commit/6575800b434dbf83ea0215bc5c43c02128bcca13))
* **release:** paginate required CI checks before staging ([#581](https://github.com/SlimPlanet/SlimFaas/issues/581)) ([39309a6](https://github.com/SlimPlanet/SlimFaas/commit/39309a6da10a271275794f13e02996091d1e8f02))
* **release:** resolve draft releases by their pending tag ([#572](https://github.com/SlimPlanet/SlimFaas/issues/572)) ([c1b70d7](https://github.com/SlimPlanet/SlimFaas/commit/c1b70d750715601e604137244128d56c14ad0bee))
* **release:** verify signed workflow artifacts in registry jobs ([#583](https://github.com/SlimPlanet/SlimFaas/issues/583)) ([f617b92](https://github.com/SlimPlanet/SlimFaas/commit/f617b92993fc19685b82af861301b22774f8eeb7))
* **release:** wait for Docker Hub image signatures ([#585](https://github.com/SlimPlanet/SlimFaas/issues/585)) ([352ffa9](https://github.com/SlimPlanet/SlimFaas/commit/352ffa9caffe3dc7ce9364ea8811ce2c5f7b5a46))

## v0.89.2

- [104eaabc](https://github.com/SlimPlanet/SlimFaas/commit/104eaabcbddaa98ef3dbc725355960ba133248cc) - Restore the active replica floor and support scheduled replica minimums (#559) (release), 2026-11-26 by *Guillaume Chervet*
- [c75b2355](https://github.com/SlimPlanet/SlimFaas/commit/c75b23553def01b97329b0dcbfde6576409cebb0) - fix: Align autoscaling PromQL with Prometheus and reduce evaluation allocations (#557), 2026-11-26 by *Guillaume Chervet*


## 0.89.1



## v0.89.1

- [6a3c38ac](https://github.com/SlimPlanet/SlimFaas/commit/6a3c38ac5e79c7c7bf41f9c23e5061521eca4336) - chore(deps): refresh packages, container images, and CI tools (#551) (release), 2026-11-18 by *Guillaume Chervet*


## 0.89.0



## v0.89.0

- [186a434a](https://github.com/SlimPlanet/SlimFaas/commit/186a434a7ea40c828db017a603dc4dd031a2d9d0) - feat(SlimFas): Make UI live traffic the dashboard home and inspect actors in context (#549) (release), 2026-11-18 by *Guillaume Chervet*


## 0.88.2

- [f06d9432](https://github.com/SlimPlanet/SlimFaas/commit/f06d9432c8d27dd57cc5b7cc80d5aa692eee6f65) - chore: limit Dependabot to security updates (#546), 2026-11-18 by *Guillaume Chervet*


## v0.88.2

- [981b681f](https://github.com/SlimPlanet/SlimFaas/commit/981b681f593beaf3c66a81663f7ac43575294132) - Fix SlimData recovery and validate macOS, Podman and Kubernetes reliability (#506) (release), 2026-11-18 by *Guillaume Chervet*


## 0.88.1



## v0.88.1

- [6897512d](https://github.com/SlimPlanet/SlimFaas/commit/6897512d6c19ef8234e187ba38d38be3ee5cc5ea) - fix(SlimFaas): wait for stopping nodes on Ctrl+Break and retry bundle cleanup on Windows (#401), 2026-11-14 by *Guillaume Delahaye*
- [2adcbbe3](https://github.com/SlimPlanet/SlimFaas/commit/2adcbbe37b84c8e342d06d652ad6b96799a86488) - fix(slimfaas-mcp): read path item parameters and component parameter references (#516) (release), 2026-11-14 by *Asish*


## 0.88.0



## v0.88.0

- [766cb5ca](https://github.com/SlimPlanet/SlimFaas/commit/766cb5caafc634565abe94624eb06a1d2adc8b46) - feat(dashboard): pair workload queues and visualize Data traffic (#503) (release), 2026-11-07 by *Guillaume Chervet*


## v0.87.1

- [bd26db5d](https://github.com/SlimPlanet/SlimFaas/commit/bd26db5d417e7fef82e2148d38eb317d650a0149) - fix(clients): cancel the sync stream when the handler fails after starting the response (#492) (#493) (release), 2026-11-07 by *Asish*


## 0.87.0



## v0.87.0

- [1f5c5c5c](https://github.com/SlimPlanet/SlimFaas/commit/1f5c5c5c0cade6415ee41addd57a7f9ec4fc6488) - feat: durable Streams with HTTP and WebSocket consumers (#491) (release), 2026-11-04 by *Guillaume Chervet*
- [dbc5c5ef](https://github.com/SlimPlanet/SlimFaas/commit/dbc5c5ef2c502c3fff482c550a11a1b05b84d1de) - feat: durable dead letter queues with private-by-default APIs and dashboards (#484), 2026-11-04 by *Guillaume Chervet*


## 0.86.3



## 0.86.4



## v0.86.4

- [7f81422b](https://github.com/SlimPlanet/SlimFaas/commit/7f81422b5572d6bfc42313a29677a09ca8851486) - fix(Jobs): queue Default jobs under the name the jobs worker reads (#494) (#495) (release), 2026-11-02 by *Asish*


## v0.86.3

- [e9e42e1c](https://github.com/SlimPlanet/SlimFaas/commit/e9e42e1cb44a3a5df58fbab4f1c44f489844517d) - fix(slimfaas-mcp): send header parameters as request headers (#489) (#490) (release), 2026-11-02 by *Asish*


## 0.86.2



## v0.86.2

- [1cff8913](https://github.com/SlimPlanet/SlimFaas/commit/1cff8913a6934a5c157abfc6d6d580cc5f4b4413) - fix(slimfaas-mcp): encode path parameters as single URL segments (#487) (#488) (release), 2026-11-02 by *Asish*


## 0.86.1



## v0.86.1

- [325c4bbe](https://github.com/SlimPlanet/SlimFaas/commit/325c4bbe00db187b3068a3524ccc6813a6b60f42) - fix(slimfaas-mcp): send only the body argument as the JSON request body (#485) (#486) (release), 2026-10-31 by *Asish*
- [89efdaca](https://github.com/SlimPlanet/SlimFaas/commit/89efdaca5e84934b874507d116d4fbefc05660d5) - docs(autoscaling): explain how to combine SlimFaas with a HorizontalPodAutoscaler (#186) (#482), 2026-10-31 by *Asish*


## 0.86.0



## v0.86.0

- [112482a7](https://github.com/SlimPlanet/SlimFaas/commit/112482a7e420d104baccfb9360330204e6b8bad5) - feat(dashboard): show job queues and their message exchanges (#468) (#483) (release), 2026-10-30 by *NopeCharon*


## 0.85.1



## v0.85.1

- [0816350f](https://github.com/SlimPlanet/SlimFaas/commit/0816350f2966cc1d9f5dc417c6c2972e3213ff67) - fix(slimfaas-mcp): keep single-property JSON request bodies as objects (#171) (#470) (release), 2026-10-29 by *NopeCharon*


## 0.85.0



## v0.85.0

- [3af14d57](https://github.com/SlimPlanet/SlimFaas/commit/3af14d57e1b496717eff82d59af2e39a8a6baab8) - fix(Jobs): validate cron fields and run N/step to the end of the field (#480) (#481) (release), 2026-10-29 by *NopeCharon*
- [289555bc](https://github.com/SlimPlanet/SlimFaas/commit/289555bc59ac4d276536d48241e0664b006b3070) - chore(deps): update .NET and JavaScript dependencies (#479), 2026-10-27 by *Guillaume Chervet*
- [30783a49](https://github.com/SlimPlanet/SlimFaas/commit/30783a49ad785955d7fbe9387df8cc26527fee48) - feat(Jobs): evaluate cron schedules in an optional IANA time zone (#426) (#469)(release), 2026-10-27 by *NopeCharon*


## 0.84.16



## v0.84.16

- [bfbd344a](https://github.com/SlimPlanet/SlimFaas/commit/bfbd344a9cc0abd5e1911563f998e488274c6698) - fix: make the Windows guided tour repeatable (#444) (release), 2026-10-01 by *Guillaume Chervet*
- [36e33aa4](https://github.com/SlimPlanet/SlimFaas/commit/36e33aa4e37781e74adf23e6f82a0353b54d560b) - fix(doc): Podman Compose onboarding and validate the Get Started tours (#442), 2026-09-29 by *Guillaume Chervet*


## 0.84.15



## v0.84.15

- [28da9d23](https://github.com/SlimPlanet/SlimFaas/commit/28da9d23883e9b9d27450d267db1402d4665655c) - fix(SlimData): classify transient Raft endpoint failures as unavailable (#440) (release), 2026-09-29 by *Guillaume Chervet*


## 0.84.14



## v0.84.14

- [b3638d13](https://github.com/SlimPlanet/SlimFaas/commit/b3638d13d6fb25ac8b58a2b23d436a230a807c3e) - fix(SlimData): preserve Raft members during pod replacement (#434) (release), 2026-09-24 by *Guillaume Chervet*


## 0.84.13



## v0.84.13

- [ea888cfa](https://github.com/SlimPlanet/SlimFaas/commit/ea888cfa07052f9db8fc736f3992e7001de4e998) - chore(deps): refresh Docker images and .NET/JavaScript packages (#432) (release), 2026-09-23 by *Guillaume Chervet*


## 0.84.12



## v0.84.12

- [f5be9eb7](https://github.com/SlimPlanet/SlimFaas/commit/f5be9eb730528df1daa02b8fd7c1621d22db0aaa) - fix(SlimData): upgrade Raft and diagnose leaderless clusters (#403) (release), 2026-09-23 by *Guillaume Chervet*


## 0.84.11



## v0.84.11

- [b490a555](https://github.com/SlimPlanet/SlimFaas/commit/b490a555110df4f77f9825cd096b1fd440ca1fb1) - fix: remove false path visibility warnings (#428) (release), 2026-09-22 by *Guillaume Chervet*


## 0.84.10



## v0.84.10

- [8c47c685](https://github.com/SlimPlanet/SlimFaas/commit/8c47c6856e9f89518c48e5f29761b2b3031d3ee0) - fix(SlimData): recover command batching after idle worker failures (#425) (release), 2026-09-21 by *Guillaume Chervet*
- [c4f5bf62](https://github.com/SlimPlanet/SlimFaas/commit/c4f5bf625db36ef740a6efaf5545dbd6e3645574) - fix(security): classify callers by connection address only and verify the API-server certificate by default (#406, #407) (#415), 2026-09-18 by *Guillaume Delahaye*
- [b7cdd8b1](https://github.com/SlimPlanet/SlimFaas/commit/b7cdd8b1ee50f73aa754140a59f23ca5218e0a67) - build: NuGet Central Package Management (#395) (#400), 2026-09-15 by *Guillaume Delahaye*
- [fe3b08e7](https://github.com/SlimPlanet/SlimFaas/commit/fe3b08e779e3633a24e5f6ad6c7217a6e311341c) - test(SlimFaas): drive the SlimJobsWorker tests by mock signals instead of wall-clock delays (#397), 2026-09-14 by *Guillaume Delahaye*


## 0.84.9



## v0.84.9

- [3da11da0](https://github.com/SlimPlanet/SlimFaas/commit/3da11da0f2958720ee493ca3b84e9e6aa6dfe2d0) - build: analyzer remediation phases 2-4 (#358) (#394) (release), 2026-09-14 by *Guillaume Delahaye*


## 0.84.8



## v0.84.8

- [4da3d1de](https://github.com/SlimPlanet/SlimFaas/commit/4da3d1defc243c50353f620c0fdf590c983b8bdd) - build: enforce warnings-as-errors and all .NET analyzers repository-wide (#358, phases 0-1) (#361), 2026-09-13 by *Guillaume Delahaye*


## 0.84.7



## v0.84.7

- [da5a5723](https://github.com/SlimPlanet/SlimFaas/commit/da5a57234923394e210f07df124fb016cf900c5a) - fix(autoscaling): a wake-up no longer consumes the scale-up policy budget (#371) (release), 2026-09-13 by *Guillaume Delahaye*


## 0.84.6



## v0.84.6

- [5fde3b93](https://github.com/SlimPlanet/SlimFaas/commit/5fde3b9377cba35e11e711e1e38fa7aad64eb358) - perf(SlimData): single-pass queue dequeue (~3×), O(N + M) callbacks (~5×), reserved IP kept across snapshots (#343) (release), 2026-09-12 by *Guillaume Delahaye*
- [59e421ce](https://github.com/SlimPlanet/SlimFaas/commit/59e421ce5f093ae23bbd220c52bb8b40fdea8bef) - test(SlimFaas): give the child process tree test explicit deadlines (#360), 2026-09-11 by *Guillaume Delahaye*
- [1c8f7bf8](https://github.com/SlimPlanet/SlimFaas/commit/1c8f7bf812a3c84139f9794377ee2cd459615a79) - test(SlimData): make the dynamic timing batcher test deterministic (#357), 2026-09-11 by *Guillaume Delahaye*


## 0.84.5



## v0.84.5

- [b10640f0](https://github.com/SlimPlanet/SlimFaas/commit/b10640f036963f33af3702740254e921173cda42) - fix(dashboard): order request and publication animations (#355) (release), 2026-09-11 by *Guillaume Chervet*
- [9e1bf449](https://github.com/SlimPlanet/SlimFaas/commit/9e1bf44967d344ef2115ef09e046aee1147b42ba) - doc: Clarify AGENTS.md language requirement for short descriptions (#349), 2026-09-11 by *Copilot*


## 0.84.4



## v0.84.4

- [608bb6ca](https://github.com/SlimPlanet/SlimFaas/commit/608bb6ca995b6f54085831ff21d0283a5b02d62c) - fix: recover job dispatch after stalled SlimData operations (#353) (release), 2026-09-11 by *Guillaume Chervet*


## 0.84.3



## v0.84.3

- [96914ddf](https://github.com/SlimPlanet/SlimFaas/commit/96914ddf5bba855a70eda9a14e9a89ba52f9d1df) - fix: resume CPU rate limiting after idle recovery (#345) (release), 2026-09-10 by *Guillaume Chervet*


## 0.84.2



## v0.84.2

- [59a8bb73](https://github.com/SlimPlanet/SlimFaas/commit/59a8bb73bf876199cb9aad8a091f9f6321bbae58) - fix: enforce scale-down policy budgets (#350) (release), 2026-09-10 by *Guillaume Chervet*


## 0.84.1
