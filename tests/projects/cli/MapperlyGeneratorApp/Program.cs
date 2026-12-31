using Riok.Mapperly.Abstractions;

var car = new Car("Civic", 4, Manufacturer.Honda);
var dto = CarMapper.ToDto(car);
Console.WriteLine($"model={dto.Model} doors={dto.DoorCount} maker={dto.Maker}");

public enum Manufacturer { Honda, Toyota }
public sealed record Car(string Name, int NumberOfDoors, Manufacturer Maker);
public sealed record CarDto(string Model, int DoorCount, string Maker);

[Mapper]
public static partial class CarMapper
{
    [MapProperty(nameof(Car.Name), nameof(CarDto.Model))]
    [MapProperty(nameof(Car.NumberOfDoors), nameof(CarDto.DoorCount))]
    public static partial CarDto ToDto(Car car);
}
