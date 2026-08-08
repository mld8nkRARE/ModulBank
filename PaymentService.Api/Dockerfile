FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY PaymentService.sln ./
COPY PaymentService.Domain/PaymentService.Domain.csproj PaymentService.Domain/
COPY PaymentService.Application/PaymentService.Application.csproj PaymentService.Application/
COPY PaymentService.Infrastructure/PaymentService.Infrastructure.csproj PaymentService.Infrastructure/
COPY PaymentService.Api/PaymentService.Api.csproj PaymentService.Api/
RUN dotnet restore PaymentService.Api/PaymentService.Api.csproj

COPY PaymentService.Domain/ PaymentService.Domain/
COPY PaymentService.Application/ PaymentService.Application/
COPY PaymentService.Infrastructure/ PaymentService.Infrastructure/
COPY PaymentService.Api/ PaymentService.Api/
RUN dotnet publish PaymentService.Api/PaymentService.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "PaymentService.Api.dll"]