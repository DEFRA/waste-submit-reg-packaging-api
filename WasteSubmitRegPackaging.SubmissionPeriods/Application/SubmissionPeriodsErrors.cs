using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.SubmissionPeriods.Application;

internal static class SubmissionPeriodsErrors
{
    public static readonly Error ProducerSizeNotForComplianceSchemes = Error.Validation(
        "submission_periods.producer_size_not_for_compliance_schemes",
        "A producer size only applies to a direct producer: a compliance scheme reports for large and small members.");
}
