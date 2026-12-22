using WasteSubmitRegPackagingApi.Test.Support;

// The service under test, once for the whole run: one Postgres with the changelog applied, and one host.
[assembly: AssemblyFixture(typeof(ServiceFixture))]
