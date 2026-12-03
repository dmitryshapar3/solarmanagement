# Mobile energy UI parity

The React Native energy screen uses the existing civil-calendar period controls for Production, Export, and Balance. The dashboard's “Today’s energy balance” reuses the Balance read endpoint instead of recomputing money in the client. The app preserves unmeasured hours and unknown rates, and shares reports as authenticated CSV downloads. The Settings tariff form stores the same optional gross monthly fee and fixed per-kWh rate that the web form uses.

## Release coordination

1. Deploy the companion web API revision before distributing the iOS app. The new app uses `GET /api/energy/balance`; the existing web Balance and authenticated CSV routes stay compatible.
2. On the Mac, fetch this branch and run the project's supported Node, mobile tests, signing configuration, and Xcode package checks. On an iPhone or simulator verify the Energy tabs, period preservation, today card, CSV share sheet, and Settings save/reload.
3. Re-run the native StoreKit tests and review the current dependency audit before signing a release. Do not waive audit failures or submit on the strength of TypeScript tests alone.
4. Sign and submit the release only in the separately requested App Store step. No version number, signing, or App Store record is changed by this patch.
