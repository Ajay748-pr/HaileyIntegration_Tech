using FuzzySharp;
using HaileyIntegration.Tech.Models;
using HaileyIntegration.Tech.Models.Dto;
using HaileyIntegration.Tech.Services.Downstream;
using Microsoft.Extensions.Logging;
using ServiceReference1;
using System.Text.RegularExpressions;

namespace HaileyIntegration.Tech.Quinyx;

public sealed partial class QuinyxEmployeeUpdater(
    IQuinyxService quinyxService,
    IVismaService vismaService,
    ILogger<QuinyxEmployeeUpdater> logger)
{
    [GeneratedRegex(@"[^0-9A-Za-z]")]
    private partial Regex NonAlphanumericRegex();
    public async Task<SyncResult> ExecuteAsync(HaileyDeatils details, CancellationToken ct = default)
    {
        var employmentNumber = details.HaileyEmployeeDetails?.JobData?.General?.EmploymentNumber;
        if (string.IsNullOrEmpty(employmentNumber)
            || string.IsNullOrEmpty(details.HaileyEmployeeDetails!.JobData!.General!.CompanyEmail)
           // || string.IsNullOrEmpty(details.HaileyManagerEmployeeNumber)
            || string.IsNullOrEmpty(details.HaileyEmployeeDetails.OrganizationalBelonging?.DepartmentId)
            || details.HaileyEmployeeDetails.JobData.Employment?.DateOfJoining == null)
        {
            logger.LogError("Required fields are missing.");
            return new SyncResult
            {
                Success = false,
                EmployeeNumber = employmentNumber,
                TargetSystem = "Quinyx",
                ErrorCode = "404",
                Message = "required fields are missing"
            };
        }

        logger.LogInformation(
            "UpdateEmployee starting for EmploymentNumber={EmploymentNumber}", employmentNumber);

        var (apiKey, unit) = await MapApiKeyAsync(details, ct);
        if (string.IsNullOrEmpty(apiKey))
        {
            return new SyncResult
            {
                Success = false,
                EmployeeNumber = employmentNumber,
                TargetSystem = "Quinyx",
                ErrorCode = "404",
                Message = "No matching unit found"
            };
        }
        var categories = await quinyxService.GetCategoriesAsync(ct: ct);
        var staffCategory = categories.FirstOrDefault(c => c.categoryName == "Beh. app Medarbetare");
        if (staffCategory is null)
            logger.LogWarning("No Quinyx category matched 'Beh. app Medarbetare'.");

        var quinyxEmployee = MapToQuinyxEmployee(details, unit);
        
        if (staffCategory is not null)
        {
            quinyxEmployee.staffCat = staffCategory.id;
            quinyxEmployee.staffCatSpecified = true;
        }

        // Look up the employee in Quinyx by badgeNo (Hailey employmentNumber) before updating.
        var existingEmployee = await quinyxService.GetEmployeeAsync(employmentNumber, apiKey, ct);
        if (existingEmployee is null)
        {
            logger.LogWarning(
                "Employee with badgeNo={BadgeNo} not found in Quinyx;  ", employmentNumber);

            // New employee: create the matching SUBACCOUNT segment value in Visma.
            var dimensionRequest = MapToVismaDimensionRequest(details);
            var vismaResult = await vismaService.SyncDimensionAsync(dimensionRequest, ct);
            if (!vismaResult.Success)
            {
                logger.LogWarning(
                    "Visma dimension sync failed for badgeNo={BadgeNo}: {ErrorCode} {Message}",
                    employmentNumber, vismaResult.ErrorCode, vismaResult.Message);
            }
        }
        else
        {
            quinyxEmployee.restId= existingEmployee.restId;
            quinyxEmployee.restIdSpecified = true;

        }
            var result = await quinyxService.UpdateEmployeeAsync(quinyxEmployee, apiKey, ct);

        logger.LogInformation(
            "UpdateEmployee completed. Success={Success} EmployeeNumber={EmployeeNumber} Message={Message}",
            result.Success, result.EmployeeNumber, result.Message);

        result.ApiKey = apiKey;
        return result;
    }

    // Returns the Quinyx unit API key for the employee's department, plus the department name
    // to use as extSectionId when the match was made on the parent department.
    private async Task<(string? ApiKey, string? Unit)> MapApiKeyAsync(HaileyDeatils details, CancellationToken ct)
    {
        var departments = details.HaileyCompany?.Departments ?? [];
        var departmentId = details.HaileyEmployeeDetails.OrganizationalBelonging?.DepartmentId;
        var department = departments.FirstOrDefault(x => x.Id == departmentId);
        if (string.IsNullOrEmpty(department?.Name))
        {
            logger.LogWarning("Department {DepartmentId} not found in haileyCompany.departments.", departmentId);
            return (null, null);
        }

        if (quinyxService.quinyxGroups?.Contains(department.Name, StringComparison.OrdinalIgnoreCase) != true)
        {
            return (null, null);
        }

        var units = await quinyxService.GetUnitsAPIKeyAsync(ct);
        var matchedUnit = units.FirstOrDefault(u => Fuzz.Ratio(u.name, department.Name) >= 80);
        if (matchedUnit is not null)
        {
            return (matchedUnit.API_key, null);
        }

        var parentDepartment = departments.FirstOrDefault(x => x.Id == department.BelongingToDepartmentId);
        if (string.IsNullOrEmpty(parentDepartment?.Name))
        {
            return (null, null);
        }

        matchedUnit = units.FirstOrDefault(u => Fuzz.Ratio(u.name, parentDepartment.Name) >= 70);
        return (matchedUnit?.API_key, department.Name);
    }

    // End date depends on the employment type:
    // FixedTerm          → terms.endOfFixedTerm
    // Permanent          → jobData.employment.lastDayOfEmployment
    // ProbationaryPeriod → terms.endOfProbationaryPeriod
    // Unknown type or no date for the type → falls back to the employment's endDate.
    private DateOnly? isActiveUser(HaileyDeatils details, EmploymentItem employment)
    {
        var employmentType = employment.Terms?.EmploymentType;
        var normalizedType = employmentType?.Replace(" ", "").Replace("_", "").Replace("-", "").ToLowerInvariant();
        

        DateOnly? endDate = normalizedType switch
        {
            "fixedterm" => employment.Terms?.EndOfFixedTerm,
            "permanent" => details.HaileyEmployeeDetails.JobData?.Employment?.LastDayOfEmployment,
            "probationaryperiod" or "probationary" => employment.Terms?.EndOfProbationaryPeriod,
            _ => null
        };
      
            return endDate;
    }

    private static VismaDimensionRequest MapToVismaDimensionRequest(HaileyDeatils src)
    {
        var employee = src.HaileyEmployeeDetails;
        var firstName = employee.Personal?.General?.FirstName;
        var lastName = employee.Personal?.General?.LastName;

        return new VismaDimensionRequest
        {
            SegmentValues =
            [
                new VismaSegmentValue
                {
                    Operation = "Insert",
                    Value = employee.JobData!.General!.EmploymentNumber!,
                    Description = new VismaLocalizedValue { Value = $"{firstName} {lastName}" },
                    Active = new VismaBooleanValue { Value = true }
                }
            ],
            DimensionId = "SUBACCOUNT",
            SegementId = 3,
            Description = new VismaLocalizedValue { Value = "3" }
        };
    }

    private UpdateEmployee MapToQuinyxEmployee(HaileyDeatils src, string? unit)
    {
        var employee = src.HaileyEmployeeDetails;
        var sensitive = employee.Personal?.Sensitive;
        var contact = employee.Personal?.ContactInformation;
        var dest = new UpdateEmployee
        {
            badgeNo = employee.JobData.General.EmploymentNumber,
            givenName = employee.Personal?.General?.FirstName,
            familyName = employee.Personal?.General?.LastName,
            email = employee.JobData.General.CompanyEmail,

            socsecNo = sensitive?.PersonalIdentityNumber is { } pin
                ? NonAlphanumericRegex().Replace(pin, "")
                : null,
            address1 = contact?.StreetAddress,
            zip = contact?.PostalCode,
            city = contact?.City,
            country = contact?.Country,
            // Manager is optional; leave reportingTo unset when Hailey has no manager.
            reportingTo = string.IsNullOrWhiteSpace(src.HaileyManagerEmployeeNumber) ? null : src.HaileyManagerEmployeeNumber,
            
            extSectionId = unit,
        };
        
        var today = DateOnly.FromDateTime(DateTime.Today);
        // Use the employment that ends last, not whichever one Hailey lists first.
        var endDate = (src.HaileyEmployeeDetails.JobData.Employment.Employments ?? [])
            .Where(e => e is not null)
            .Select(e => isActiveUser(src, e))
            .Max();
        if (endDate.HasValue)
        {
            dest.leaveDate = endDate.Value.ToDateTime(TimeOnly.MinValue);
            dest.leaveDateSpecified = true;
        }
        if (endDate.HasValue && endDate.Value <= today)
        {
            dest.active = 0;
            dest.activeSpecified = true;
            dest.passive = 1;
            dest.passiveSpecified = true;
        }
        if (!string.IsNullOrWhiteSpace(sensitive?.Gender))
        {
            dest.sex = sensitive.Gender.Trim().ToLower() switch
            {
                "male" => 0,
                "female" => 1,
                _ => 3
            };
            dest.sexSpecified = true;
        }

        if (sensitive?.DateOfBirth.HasValue == true)
        {
            dest.dateOfBirth = sensitive.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue);
            dest.dateOfBirthSpecified = true;
        }
        else
        {
            dest.dateOfBirthSpecified = false;
        }

        if (employee.JobData.Employment?.DateOfJoining.HasValue == true)
        {
            dest.employedDate = employee.JobData.Employment.DateOfJoining.Value.ToDateTime(TimeOnly.MinValue);
            dest.employedDateSpecified = true;
        }
        
        return dest;
    }

}
