// All figures are synthetic. Prices are annual amounts in integer SAR halalas.
public sealed record Estimate(bool Eligible, long? AnnualHalalas, string Currency);
public sealed record RateReply(string Build, Estimate Price);

public static class Rates
{
    public static IResult Legacy(int members)
    {
        if (members is < 1 or > 500) return Results.BadRequest();
        long monthly = members >= 20 ? 7_985L : 8_451L;
        var price = members > 100 ? new Estimate(false, null, "SAR")
            : new Estimate(true, checked(12 * monthly * members), "SAR");
        return Results.Ok(new RateReply("legacy", price));
    }

    public static IResult Extracted(int members, string build)
    {
        if (members is < 1 or > 500) return Results.BadRequest();
        if (members > 100) return Results.Ok(new RateReply(build, new Estimate(false, null, "SAR")));

        // The trial deployment has one intentional migration defect at exactly 20.
        int minimum = build == "trial" ? 21 : 20;
        long annualPerMember = members < minimum ? 101_412L : 95_820L;
        return Results.Ok(new RateReply(build,
            new Estimate(true, checked(annualPerMember * members), "SAR")));
    }
}
