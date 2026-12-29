# Electricity invoice reconciliation

The authenticated balance compares a supplier's settled import with an estimate from inverter observations. The two sources remain independent. Enter invoice data only in the installation's private database. Keep invoice files, account numbers, names and bank details out of source control and application logs.

## Recording a period

Use the existing installation-scoped `AppSettings` section `GridInvoices`. Each row has the inclusive first local date as its key in `yyyy-MM-dd` format. The value is a JSON object. The following example uses synthetic amounts.

```json
{
  "from": "2025-03-02",
  "through": "2025-03-31",
  "timeZoneId": "Europe/Warsaw",
  "tariff": {
    "tradingPln": 10,
    "capacityPln": 4,
    "networkPln": 6,
    "vatPercent": 23,
    "netRates": [0.6, 0.4]
  },
  "importKwh": 100,
  "exportKwh": 0,
  "energyPln": 83.80,
  "distributionPln": 59.20,
  "grossPln": 143,
  "depositUsedPln": 3,
  "paidOn": "2025-04-04"
}
```

Only the two dates and time zone are needed for a known period boundary. Omit unconfirmed fields. For a confirmed tariff, provide all three fixed components including VAT, the VAT percentage and each variable rate before VAT. Amounts on the supplier's statement include line rounding. Store the stated totals. The estimate uses the combined price per kWh without rounding intermediate hours.

Before importing, validate the entire installation's list with `GridInvoice.ValidatePeriods`. Periods in the same time zone cannot overlap. Perform inserts in one transaction after a verified backup. A repeated import must accept identical values and reject conflicting ones. The application reads these rows on demand. Editing purchase settings leaves them intact.

## Reading the result

* The month view uses the invoice beginning that month when unique. Explicit date ranges keep the dates selected. Local midnights define the interval, including both occurrences of an autumn clock change.
* Each period charges its full fixed amount once at the first midnight. The daily rate card also shows the monthly amount for context. A date outside a verified tariff uses the estimated rates from settings.
* For each fully observed eligible hour the estimate buys positive net imports and values positive net exports separately. Hours before the export contract receive no export credit.
* A gap over ten minutes leaves the affected hours unpriced. The page shows the missing duration and the measured energy on the remaining segments separately. A residual import difference is shown only when the incomplete segments have no observed export.
* The difference before deposits compares the supplier's gross bill with measured purchase cost plus fixed charges. The amount due deducts the deposit actually used. The estimated credit earned on new exports belongs to the inverter estimate.
* Archive recovery requests at most fourteen six-hour windows per read. It inserts only new timestamps inside measurement gaps. It never replaces existing readings or fills gaps from invoice totals. Unchanged windows older than two days are retried after six hours.
