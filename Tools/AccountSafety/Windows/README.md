# ipatool-guard 1.3.8.1 · Windows x64

Built from the complete [Sorvigolova/ipatool 1.3.8 release](https://github.com/Sorvigolova/ipatool/releases/tag/v1.3.8). Uses upstream's Catalina AppleMediaServices backend and bundled CoreADI, including provisioning and machine sync. No patch from PR #5, Android package download, or previous helper state is needed.

IPA Desktop's safeguards remain: no saved Apple password, no silent sign-in, and no password replay after transport failures or rejection. Explicit Store device actions, validated redirects and user-entered 2FA remain supported.

The updater retains the previously installed engine for rollback. IPA Desktop caches verified original archives and applies the license returned for the current account. macOS and Linux use the same engine in the application bundle.

A new login clears stale cookies. Submitting a requested 2FA code retains the cookies from the first phase.
