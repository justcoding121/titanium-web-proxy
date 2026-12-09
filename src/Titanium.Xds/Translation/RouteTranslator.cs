using Titanium.Xds.Wire.Config.Route.V3;
using Titanium.Web.Proxy.Abstractions.Routing;
using XdsRoute = Titanium.Xds.Wire.Config.Route.V3.Route;
using XdsRouteMatch = Titanium.Xds.Wire.Config.Route.V3.RouteMatch;

namespace Titanium.Xds.Translation;

public static class RouteTranslator
{
    public static TranslationResult<IReadOnlyList<RouteConfig>> Translate(RouteConfiguration routeConfiguration)
    {
        if (string.IsNullOrWhiteSpace(routeConfiguration.Name))
        {
            return TranslationResult<IReadOnlyList<RouteConfig>>.Fail(new TranslationError
            {
                ResourceName = "(unnamed)",
                FieldPath = "name",
                Message = "route configuration name is required",
            });
        }

        var routes = new List<RouteConfig>();
        var order = 0;
        foreach (var vhost in routeConfiguration.VirtualHosts)
        {
            foreach (var route in vhost.Routes)
            {
                order++;
                var id = $"{routeConfiguration.Name}-{order}";
                if (route.Match is null)
                {
                    return TranslationResult<IReadOnlyList<RouteConfig>>.Fail(new TranslationError
                    {
                        ResourceName = routeConfiguration.Name,
                        FieldPath = $"virtual_hosts[].routes[{order - 1}].match",
                        Message = "route match is required",
                    });
                }

                var matchResult = BuildMatch(routeConfiguration.Name, order - 1, route.Match, vhost);
                if (!matchResult.IsSuccess)
                {
                    return TranslationResult<IReadOnlyList<RouteConfig>>.Fail(matchResult.Error!);
                }

                var match = matchResult.Value!;
                RouteConfig config;
                switch (route.ActionCase)
                {
                    case XdsRoute.ActionOneofCase.RouteAction:
                        config = new RouteConfig
                        {
                            Id = id,
                            Order = order,
                            Match = match,
                            ClusterId = route.RouteAction.Cluster,
                        };
                        break;
                    case XdsRoute.ActionOneofCase.DirectResponse:
                        config = new RouteConfig
                        {
                            Id = id,
                            Order = order,
                            Match = match,
                            ClusterId = string.Empty,
                            DirectResponse = new DirectResponseConfig { Status = (int)route.DirectResponse.Status },
                        };
                        break;
                    case XdsRoute.ActionOneofCase.Redirect:
                        return TranslationResult<IReadOnlyList<RouteConfig>>.Fail(new TranslationError
                        {
                            ResourceName = routeConfiguration.Name,
                            FieldPath = $"virtual_hosts[].routes[{order - 1}].redirect",
                            Message = "redirect actions are not supported yet",
                        });
                    default:
                        return TranslationResult<IReadOnlyList<RouteConfig>>.Fail(new TranslationError
                        {
                            ResourceName = routeConfiguration.Name,
                            FieldPath = $"virtual_hosts[].routes[{order - 1}].action",
                            Message = "unsupported route action",
                        });
                }

                routes.Add(config);
            }
        }

        return TranslationResult<IReadOnlyList<RouteConfig>>.Ok(routes);

        static TranslationResult<Titanium.Web.Proxy.Abstractions.Routing.RouteMatch> BuildMatch(
            string resourceName,
            int routeIndex,
            XdsRouteMatch routeMatch,
            VirtualHost vhost)
        {
            string? path;
            PathMatchKind pathKind;
            switch (routeMatch.PathSpecifierCase)
            {
                case XdsRouteMatch.PathSpecifierOneofCase.Prefix:
                    path = routeMatch.Prefix;
                    pathKind = PathMatchKind.Prefix;
                    break;
                case XdsRouteMatch.PathSpecifierOneofCase.Path:
                    path = routeMatch.Path;
                    pathKind = PathMatchKind.Exact;
                    break;
                default:
                    return TranslationResult<Titanium.Web.Proxy.Abstractions.Routing.RouteMatch>.Fail(new TranslationError
                    {
                        ResourceName = resourceName,
                        FieldPath = $"virtual_hosts[].routes[{routeIndex}].match",
                        Message = "unsupported path match",
                    });
            }

            return TranslationResult<Titanium.Web.Proxy.Abstractions.Routing.RouteMatch>.Ok(
                new Titanium.Web.Proxy.Abstractions.Routing.RouteMatch
                {
                    Path = path,
                    PathKind = pathKind,
                    Host = vhost.Domains is { Count: > 0 } ? vhost.Domains[0] : null,
                });
        }
    }
}
